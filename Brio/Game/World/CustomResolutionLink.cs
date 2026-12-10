using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Brio.Game.World;

/// <summary>
/// Optional link to the Custom Resolution plugin (by 0x0ade, in the official plugin list).
/// With it, BillyBrio renders transparent screenshots at twice the chosen size and shrinks
/// them down for super smooth edges. Without it, everything still works at screen size.
/// </summary>
public static class CustomResolutionLink
{
    public const string InternalName = "CustomResolution2782";
    public const string DisplayName = "Custom Resolution";

    private static DateTime s_lastCheck = DateTime.MinValue;
    private static bool s_installed;

    /// <summary>Is Custom Resolution installed and running? (checked every couple of seconds)</summary>
    public static bool IsInstalled
    {
        get
        {
            if((DateTime.UtcNow - s_lastCheck).TotalSeconds > 2)
            {
                s_lastCheck = DateTime.UtcNow;
                try
                {
                    s_installed = Brio.TryGetService<IDalamudPluginInterface>(out var pi)
                        && pi.InstalledPlugins.Any(p => p.InternalName == InternalName && p.IsLoaded);
                }
                catch { s_installed = false; }
            }
            return s_installed;
        }
    }

    /// <summary>Opens the plugin installer on Custom Resolution so it's one click to install.</summary>
    public static void OpenInstaller()
    {
        try
        {
            if(Brio.TryGetService<IDalamudPluginInterface>(out var pi))
            {
                pi.OpenPluginInstallerTo(searchText: "Custom Resolution");
                Brio.PopToast("Search for \"Custom Resolution\" (by 0x0ade) and click Install.\nIt's in the official plugin list, no custom repo needed.", "BillyBrio");
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't open the plugin installer.");
            Brio.PopToast("Open /xlplugins and search for \"Custom Resolution\" (by 0x0ade).", "BillyBrio");
        }
    }

    // ---------- Changing the resolution for a screenshot ----------

    private record DisplayState(bool Enabled, bool IsScale, float Scale, int Width, int Height);
    private static DisplayState? s_saved;

    /// <summary>True while BillyBrio has changed Custom Resolution's size (until Restore).</summary>
    public static bool HasChanged => s_saved is not null;

    private static void Run(string command)
    {
        Brio.Framework.RunOnFrameworkThread(() =>
        {
            try
            {
                if(Brio.TryGetService<ICommandManager>(out var commands))
                    commands.ProcessCommand(command);
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, $"[BillyBrio] Custom Resolution command failed: {command}");
            }
        });
    }

    /// <summary>Switches Custom Resolution to exactly this size (remembering how it was).</summary>
    public static bool SetSize(int width, int height)
    {
        if(!IsInstalled)
            return false;
        s_saved ??= ReadDisplayState() ?? new DisplayState(false, true, 1f, width, height);
        Run($"/cres {width} {height}");
        Run("/cres on");
        Brio.Log.Info($"[BillyBrio] Custom Resolution set to {width}x{height} for a transparent screenshot.");
        return true;
    }

    /// <summary>Puts Custom Resolution back the way it was before the screenshot.</summary>
    public static void Restore()
    {
        var saved = s_saved;
        s_saved = null;
        if(saved is null || !IsInstalled)
            return;

        if(saved.IsScale)
            Run(FormattableString.Invariant($"/cres {saved.Scale:0.###}"));
        else
            Run($"/cres {saved.Width} {saved.Height}");
        Run(saved.Enabled ? "/cres on" : "/cres off");
        Brio.Log.Info("[BillyBrio] Custom Resolution restored.");
    }

    /// <summary>Reads Custom Resolution's saved display settings (its config file).</summary>
    private static DisplayState? ReadDisplayState()
    {
        try
        {
            if(!Brio.TryGetService<IDalamudPluginInterface>(out var pi))
                return null;
            var folder = pi.ConfigDirectory.Parent?.FullName;
            if(folder is null)
                return null;
            var path = Path.Combine(folder, InternalName + ".json");
            if(!File.Exists(path))
                return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            JsonElement display = default;
            bool found = root.TryGetProperty("V1", out var v1) && v1.TryGetProperty("Display", out display);
            if(!found)
                display = root;

            bool Bool(string name, bool fallback) => display.TryGetProperty(name, out var e) && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False) ? e.GetBoolean() : fallback;
            float Float(string name, float fallback) => display.TryGetProperty(name, out var e) && e.TryGetSingle(out var f) ? f : fallback;
            int Int(string name, int fallback) => display.TryGetProperty(name, out var e) && e.TryGetInt32(out var i) ? i : fallback;

            return new DisplayState(Bool("IsEnabled", false), Bool("IsScale", true), Float("Scale", 1f), Int("Width", 1920), Int("Height", 1080));
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't read Custom Resolution's settings.");
            return null;
        }
    }
}
