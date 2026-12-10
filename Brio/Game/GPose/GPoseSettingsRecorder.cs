using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Brio.Game.GPose;

/// <summary>
/// Read-only recorder for finding where the game keeps its own GPose settings.
///
/// Version 2:
///  * Every click/slider move in the game's UI is logged (window name, event, id), and
///    each one starts a new numbered "change", so changes label themselves.
///  * Memory that changes with no UI action nearby (camera maths, timers...) is learned
///    as noise and ignored, so it can't glue everything into one giant change.
///  * Watches much more: the GPose/event systems, post effects, the game's own global
///    data, any game window you click in (plus what it points to).
/// Nothing is ever written to the game.
/// </summary>
public unsafe class GPoseSettingsRecorder : IDisposable
{
    public enum RecorderState { Idle, Calibrating, Recording }

    private sealed class Region
    {
        public required string Name;
        public required nint Address;
        public required int Size;
        public bool Slow;                 // big areas: checked a few times a second
        public byte[] Last = [];
        public byte[] Current = [];
        public bool HasBaseline;
    }

    private sealed class Pending
    {
        public required string Region;
        public required int Offset;
        public required byte[] First;
        public byte[] Latest = [];
        public int Frames;
    }

    public sealed class ChangeGroup
    {
        public int Number;
        public double Time;
        public string Label = string.Empty;
        public List<string> UiEvents = [];
        public List<string> Lines = [];
    }

    private const double CalibrationSeconds = 3.0;
    private const double UiWindowSeconds = 1.2;      // memory changes this long after a UI action belong to it
    private const int SlowEveryFrames = 6;
    private const int MaxFollowedPerSource = 48;
    private const int FollowedSize = 0x800;
    private const int AddonSize = 0x3000;
    private const int MaxWritableSection = 64 * 1024 * 1024;

    private readonly IFramework _framework;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IAddonLifecycle _addonLifecycle;

    private readonly List<Region> _regions = [];
    private readonly HashSet<(string, int)> _noisy = [];
    private readonly Dictionary<(string, int), Pending> _pending = [];
    private readonly HashSet<string> _watchedAddons = [];
    private readonly HashSet<string> _seenAddons = [];
    private readonly Stopwatch _clock = new();
    private ChangeGroup? _openGroup;
    private double _lastUiTime = -100;
    private int _frame;
    private string _lastUiEventKey = string.Empty;

    public static GPoseSettingsRecorder? Instance { get; private set; }

    public RecorderState State { get; private set; } = RecorderState.Idle;
    public string Label { get; set; } = string.Empty;
    public List<ChangeGroup> Groups { get; } = [];
    public string? LastSavedFile { get; private set; }
    public double Elapsed => _clock.Elapsed.TotalSeconds;
    public long WatchedBytes => _regions.Sum(r => (long)r.Size);
    public int AreaCount => _regions.Count;
    public int IgnoredCount => _noisy.Count;

    public GPoseSettingsRecorder(IFramework framework, IDalamudPluginInterface pluginInterface, IAddonLifecycle addonLifecycle)
    {
        Instance = this;
        _framework = framework;
        _pluginInterface = pluginInterface;
        _addonLifecycle = addonLifecycle;
        _framework.Update += OnUpdate;
    }

    // ---------- Start / stop ----------

    public void Start()
    {
        _regions.Clear();
        _noisy.Clear();
        _pending.Clear();
        _watchedAddons.Clear();
        _seenAddons.Clear();
        Groups.Clear();
        _openGroup = null;
        LastSavedFile = null;
        _frame = 0;

        var eventFramework = EventFramework.Instance();
        AddRegion("EventFramework", (nint)eventFramework, 0x4800, false);
        AddRegion("GroupPoseModule", (nint)GroupPoseModule.Instance(), 0x140, false);
        AddRegion("PostEffectManager", (nint)PostEffectManager.Instance(), 0x48C0, false);

        if(eventFramework != null)
            FollowPointers("GPoseController", (nint)(&eventFramework->EventSceneModule.EventGPoseController), 0x3590);

        AddWritableModuleSections();

        // Any open window with "pose" in its name (the GPose menus).
        foreach(var (name, addon) in EnumerateAddons())
        {
            _seenAddons.Add(name);
            if(name.Contains("pose", StringComparison.OrdinalIgnoreCase))
                WatchAddon(name, addon);
        }

        _addonLifecycle.RegisterListener(AddonEvent.PreReceiveEvent, OnAddonEvent);

        _clock.Restart();
        _lastUiTime = -100;
        State = RecorderState.Calibrating;
        Brio.Log.Info($"[GPoseRec] Started. Watching {_regions.Count} areas ({WatchedBytes / 1024} KB). Calibrating for {CalibrationSeconds}s, don't touch anything.");
    }

    public void Stop()
    {
        if(State == RecorderState.Idle)
            return;

        _addonLifecycle.UnregisterListener(AddonEvent.PreReceiveEvent, OnAddonEvent);
        CloseGroup();
        State = RecorderState.Idle;
        _clock.Stop();
        Save();
    }

    private void AddRegion(string name, nint address, int size, bool slow)
    {
        if(address == 0 || size <= 0 || _regions.Any(r => r.Address == address))
            return;
        _regions.Add(new Region { Name = name, Address = address, Size = size, Slow = slow, Last = new byte[size], Current = new byte[size] });
    }

    private static bool IsPlausiblePointer(nint value)
        => value > 0x10000 && value < 0x7FFFFFFFFFFF && (value & 7) == 0;

    private void FollowPointers(string name, nint address, int size)
    {
        if(!IsReadable(address, size))
            return;

        int added = 0;
        for(int off = 0; off + 8 <= size && added < MaxFollowedPerSource; off += 8)
        {
            var value = *(nint*)(address + off);
            if(!IsPlausiblePointer(value))
                continue;

            if(_regions.Any(r => value >= r.Address && value < r.Address + r.Size))
                continue;

            if(!IsWritable(value, FollowedSize))
                continue; // code / read-only data can't hold settings

            AddRegion($"{name}+0x{off:X}->", value, FollowedSize, false);
            added++;
        }
    }

    private void AddWritableModuleSections()
    {
        try
        {
            var module = Process.GetCurrentProcess().MainModule;
            if(module is null)
                return;

            var b = module.BaseAddress;
            int peOffset = *(int*)(b + 0x3C);
            var fileHeader = b + peOffset + 4;
            int sectionCount = *(ushort*)(fileHeader + 2);
            int optionalSize = *(ushort*)(fileHeader + 16);
            var sections = fileHeader + 20 + optionalSize;

            for(int i = 0; i < sectionCount; i++)
            {
                var s = sections + i * 40;
                var name = Encoding.ASCII.GetString(new ReadOnlySpan<byte>((void*)s, 8)).TrimEnd('\0');
                int virtualSize = *(int*)(s + 8);
                int virtualAddress = *(int*)(s + 12);
                uint characteristics = *(uint*)(s + 36);

                const uint IMAGE_SCN_MEM_WRITE = 0x80000000;
                if((characteristics & IMAGE_SCN_MEM_WRITE) == 0 || virtualSize <= 0 || virtualSize > MaxWritableSection)
                    continue;

                int size = virtualSize & ~3;
                if(IsReadable(b + virtualAddress, size))
                    AddRegion($"Game{name}", b + virtualAddress, size, true);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[GPoseRec] Couldn't add the game's global data.");
        }
    }

    // ---------- Game windows ----------

    private static List<(string Name, nint Addon)> EnumerateAddons()
    {
        var results = new List<(string, nint)>();
        var manager = RaptureAtkUnitManager.Instance();
        if(manager == null)
            return results;

        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        int count = Math.Min((int)list.Count, 256);
        for(int i = 0; i < count; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon == null || !addon->IsVisible)
                continue;

            var name = addon->NameString;
            if(!string.IsNullOrEmpty(name))
                results.Add((name, (nint)addon));
        }

        return results;
    }

    private void WatchAddon(string name, nint addon)
    {
        if(!_watchedAddons.Add(name))
            return;

        var unit = (AtkUnitBase*)addon;
        if(IsReadable(addon, AddonSize))
            AddRegion($"Window:{name}", addon, AddonSize, false);

        if(unit->AtkValues != null && unit->AtkValuesCount > 0 && unit->AtkValuesCount < 4096)
        {
            int size = unit->AtkValuesCount * sizeof(AtkValue);
            if(IsReadable((nint)unit->AtkValues, size))
                AddRegion($"Window:{name}.Values", (nint)unit->AtkValues, size, false);
        }

        FollowPointers($"Window:{name}", addon, AddonSize);
        Brio.Log.Info($"[GPoseRec] Now also watching the game window \"{name}\".");
    }

    private void OnAddonEvent(AddonEvent type, AddonArgs args)
    {
        if(State == RecorderState.Idle || args is not AddonReceiveEventArgs receive)
            return;

        var eventType = receive.AtkEventType;
        var eventName = eventType.ToString();

        // Hover/focus/timer noise isn't a setting change.
        if(eventName.Contains("Mouse", StringComparison.OrdinalIgnoreCase) && !eventName.Contains("Click", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Focus", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Timer", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Tooltip", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Timeline", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Tween", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Roll", StringComparison.OrdinalIgnoreCase)
            || eventName.Contains("Highlight", StringComparison.OrdinalIgnoreCase))
            return;

        var name = args.AddonName;
        var now = Elapsed;
        var key = $"{name}|{eventName}|{receive.EventParam}";

        // A slider drag fires the same event every frame; keep it in one change.
        bool sameAsLast = key == _lastUiEventKey && now - _lastUiTime < UiWindowSeconds;
        _lastUiEventKey = key;
        _lastUiTime = now;

        if(State != RecorderState.Recording)
            return;

        if(!_watchedAddons.Contains(name))
            WatchAddon(name, args.Addon.Address);

        if(sameAsLast && _openGroup is not null)
            return;

        CloseGroup();
        _openGroup = new ChangeGroup { Number = Groups.Count + 1, Time = now, Label = Label };
        _openGroup.UiEvents.Add($"{name}: {eventName} ({Convert.ToInt32(eventType)}) param {receive.EventParam}");
    }

    // ---------- Every frame ----------

    private void OnUpdate(IFramework framework)
    {
        if(State == RecorderState.Idle)
            return;

        try
        {
            _frame++;
            var now = Elapsed;
            bool uiActive = now - _lastUiTime < UiWindowSeconds;

            foreach(var region in _regions)
            {
                if(region.Slow && _frame % SlowEveryFrames != 0)
                    continue;

                if(!IsReadable(region.Address, region.Size))
                    continue;

                new ReadOnlySpan<byte>((void*)region.Address, region.Size).CopyTo(region.Current);

                if(region.HasBaseline)
                    Compare(region, uiActive);

                (region.Last, region.Current) = (region.Current, region.Last);
                region.HasBaseline = true;
            }

            if(State == RecorderState.Calibrating && now >= CalibrationSeconds)
            {
                State = RecorderState.Recording;
                Brio.Log.Info($"[GPoseRec] Calibration done ({_noisy.Count} values ignored). Change the GPose settings now.");
            }

            if(_openGroup is not null && !uiActive)
                CloseGroup();
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[GPoseRec] Recorder error; stopping.");
            try { _addonLifecycle.UnregisterListener(AddonEvent.PreReceiveEvent, OnAddonEvent); } catch { }
            State = RecorderState.Idle;
        }
    }

    private void Compare(Region region, bool uiActive)
    {
        var before = region.Last;
        var after = region.Current;
        const int block = 4096;

        for(int start = 0; start < before.Length; start += block)
        {
            int len = Math.Min(block, before.Length - start);
            if(before.AsSpan(start, len).SequenceEqual(after.AsSpan(start, len)))
                continue;

            for(int i = start; i + 4 <= start + len; i += 4)
            {
                if(BitConverter.ToInt32(before, i) == BitConverter.ToInt32(after, i))
                    continue;

                var key = (region.Name, i);
                if(_noisy.Contains(key))
                    continue;

                // Changed during calibration, or with no UI action around: not a setting.
                if(State == RecorderState.Calibrating || !uiActive || _openGroup is null)
                {
                    _noisy.Add(key);
                    _pending.Remove(key);
                    continue;
                }

                if(LooksLikePointer(before, after, i))
                    continue;

                if(!_pending.TryGetValue(key, out var pending))
                {
                    pending = new Pending { Region = region.Name, Offset = i, First = before[i..(i + 4)] };
                    _pending[key] = pending;
                }

                pending.Latest = after[i..(i + 4)];
                pending.Frames++;
            }
        }
    }

    private static bool LooksLikePointer(byte[] before, byte[] after, int i)
    {
        int q = i & ~7;
        if(q + 8 > before.Length)
            return false;

        var b = (nint)BitConverter.ToInt64(before, q);
        var a = (nint)BitConverter.ToInt64(after, q);
        return IsPlausiblePointer(b) && IsPlausiblePointer(a) && (b >> 32) != 0 && (b >> 32) == (a >> 32);
    }

    private void CloseGroup()
    {
        var group = _openGroup;
        _openGroup = null;
        if(group is null)
            return;

        foreach(var p in _pending.Values.OrderBy(p => p.Region).ThenBy(p => p.Offset))
        {
            if(_noisy.Contains((p.Region, p.Offset)) || p.First.AsSpan().SequenceEqual(p.Latest))
                continue;

            var fb = BitConverter.ToSingle(p.First, 0);
            var fa = BitConverter.ToSingle(p.Latest, 0);
            var ib = BitConverter.ToInt32(p.First, 0);
            var ia = BitConverter.ToInt32(p.Latest, 0);
            group.Lines.Add($"{p.Region}+0x{p.Offset:X4}  bytes {BitConverter.ToString(p.First)} -> {BitConverter.ToString(p.Latest)}  int {ib} -> {ia}  float {fb:0.####} -> {fa:0.####}  ({p.Frames} frames)");
        }

        _pending.Clear();
        Groups.Add(group);

        var log = new StringBuilder();
        log.AppendLine($"[GPoseRec] Change #{group.Number} at {group.Time:0.0}s{(string.IsNullOrWhiteSpace(group.Label) ? "" : $" ({group.Label})")}: {string.Join(" | ", group.UiEvents)}");
        foreach(var line in group.Lines.Take(25))
            log.AppendLine("[GPoseRec]   " + line);
        if(group.Lines.Count > 25)
            log.AppendLine($"[GPoseRec]   ...and {group.Lines.Count - 25} more (see the saved file)");
        Brio.Log.Info(log.ToString());
    }

    private void Save()
    {
        try
        {
            var folder = Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "GPoseRecordings");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"gpose-recording-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.txt");

            var text = new StringBuilder();
            text.AppendLine($"Brio vanilla GPose settings recording v2, {DateTime.Now}");
            text.AppendLine($"Watched {_regions.Count} areas, {WatchedBytes / 1024} KB; ignored {_noisy.Count} values that changed on their own.");
            text.AppendLine($"Windows open at start: {string.Join(", ", _seenAddons.OrderBy(n => n))}");
            text.AppendLine($"Windows watched: {string.Join(", ", _watchedAddons.OrderBy(n => n))}");
            text.AppendLine("Areas:");
            foreach(var r in _regions)
                text.AppendLine($"  {r.Name} size 0x{r.Size:X}{(r.Slow ? " (checked 10x/s)" : "")}");
            text.AppendLine();

            foreach(var g in Groups)
            {
                text.AppendLine($"Change #{g.Number} at {g.Time:0.0}s{(string.IsNullOrWhiteSpace(g.Label) ? "" : $"  [{g.Label}]")}");
                foreach(var e in g.UiEvents)
                    text.AppendLine("  UI: " + e);
                if(g.Lines.Count == 0)
                    text.AppendLine("  (no memory changes found)");
                foreach(var line in g.Lines)
                    text.AppendLine("  " + line);
                text.AppendLine();
            }

            File.WriteAllText(path, text.ToString());
            LastSavedFile = path;
            Brio.Log.Info($"[GPoseRec] Stopped. {Groups.Count} changes recorded, saved to {path}");
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[GPoseRec] Couldn't save the recording.");
        }
    }

    // ---------- Safe memory checks ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(nint address, out MemoryBasicInformation buffer, nint length);

    private const uint MEM_COMMIT = 0x1000;
    private const uint PAGE_NOACCESS = 0x01;
    private const uint PAGE_GUARD = 0x100;
    private const uint WRITABLE = 0x04 | 0x08 | 0x40 | 0x80; // READWRITE, WRITECOPY, EXECUTE_READWRITE, EXECUTE_WRITECOPY

    private static bool IsReadable(nint address, int size) => Check(address, size, false);
    private static bool IsWritable(nint address, int size) => Check(address, size, true);

    private static bool Check(nint address, int size, bool needWrite)
    {
        if(address == 0)
            return false;

        nint end = address + size;
        nint cursor = address;
        while(cursor < end)
        {
            if(VirtualQuery(cursor, out var info, Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                return false;

            if(info.State != MEM_COMMIT || info.Protect == 0 || (info.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0)
                return false;

            if(needWrite && (info.Protect & WRITABLE) == 0)
                return false;

            cursor = info.BaseAddress + info.RegionSize;
        }

        return true;
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        try { _addonLifecycle.UnregisterListener(AddonEvent.PreReceiveEvent, OnAddonEvent); } catch { }
        if(Instance == this)
            Instance = null;
    }
}
