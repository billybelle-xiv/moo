using Brio.UI.Controls.Stateless;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Numerics;

using GameObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneBgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;
using BrioBgObjectEx = Brio.Game.WorldObjects.Interop.BgObjectEx;

namespace Brio.Game.WorldObjects;

/// <summary>
/// BillyBrio: pick pieces of the map in GPose (Ktisis style). Turn it on from the spawn menu
/// ("Pick from the map"), and every piece of the map near your camera gets a small dot.
/// Hover a dot to outline that piece, click to add it to your scene (then hide, move or
/// resize it like anything you spawned), Shift+click to hide it right away.
/// How the map is read is ported from Ktisis (GPL-3.0, github.com/ktisis-tools/Ktisis).
/// </summary>
public unsafe class MapObjectPicker : MediatorSubscriberBase, IDisposable
{
    public static MapObjectPicker? Instance { get; private set; }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly GPoseService _gPoseService;
    private readonly VirtualCameraManager _cameraManager;
    private readonly WorldObjectService _worldObjects;

    private record struct Piece(nint Address, string Path, Vector3 Position, nint Game = 0, string? Name = null)
    {
        // Its box (read when the map is read), so big things count as soon as any part is in range.
        public Vector3 BoxMin = Position;
        public Vector3 BoxMax = Position;

        public readonly float DistanceFrom(Vector3 at) => Vector3.Distance(at, Vector3.Clamp(at, BoxMin, BoxMax));
    }

    private static void ReadBox(ref Piece p)
    {
        try
        {
            var obj = (SceneObject*)p.Address;
            if(obj->GetObjectType() == GameObjectType.BgObject)
            {
                var bg = (BrioBgObjectEx*)p.Address;
                if(bg->ModelResourceHandle == null || bg->ModelResourceHandle->LoadState != 7)
                    return; // not loaded yet: asking for its box would crash
            }
            FFXIVClientStructs.FFXIV.Common.Math.AxisAlignedBounds box;
            ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)p.Address)->ComputeAxisAlignedBounds(&box);
            Vector3 min = box.Min, max = box.Max;
            if(float.IsNaN(min.X) || float.IsNaN(max.X) || Vector3.Distance(min, max) > 2000f)
                return;
            p.BoxMin = Vector3.Min(min, max);
            p.BoxMax = Vector3.Max(min, max);
        }
        catch { /* keep the plain spot */ }
    }

    /// <summary>A piece found again for a saved scene.</summary>
    public record struct Found(nint Draw, nint Game, string? Name);

    private readonly List<Piece> _pieces = [];
    private readonly HashSet<nint> _onMap = [];
    private DateTime _lastScan = DateTime.MinValue;
    private nint _outlined;
    private bool _picking;

    // A click is "press and let go without moving": dragging turns the camera like normal.
    private nint _pressedOn;
    private Piece? _pressedPiece;    // what you pressed on (the hover can change before you let go)
    private bool _pressedInScene;
    private bool _pressedShift;

    public float Range { get; set; } = 25f;
    public bool ShowDots { get; set; } = true;

    public bool Picking
    {
        get => _picking;
        set
        {
            if(_picking == value)
                return;
            _picking = value;
            if(value)
                _lastScan = DateTime.MinValue; // fresh look at the map
            else
                ClearOutline();
        }
    }

    private readonly IObjectTable _objectTable;

    public MapObjectPicker(IDalamudPluginInterface pluginInterface, IFramework framework, IGameGui gameGui, GPoseService gPoseService, VirtualCameraManager cameraManager, WorldObjectService worldObjects, IObjectTable objectTable, Mediator mediator) : base(mediator)
    {
        _objectTable = objectTable;
        _pluginInterface = pluginInterface;
        _framework = framework;
        _gameGui = gameGui;
        _gPoseService = gPoseService;
        _cameraManager = cameraManager;
        _worldObjects = worldObjects;

        mediator.Subscribe<GposeStateChangedMessage>(this, (m) => { if(!m.NewState) { Picking = false; _pieces.Clear(); _onMap.Clear(); } });
        _framework.Update += OnUpdate;
        _pluginInterface.UiBuilder.Draw += OnDraw;
        Instance = this;
    }

    // ---------- Reading the map (from Ktisis' WorldService / WorldObject) ----------

    private long _lastFullScan = -10000;

    /// <summary>Something is about to be deleted: nothing remembered from the map is touched again until it's read anew.</summary>
    public void Forget()
    {
        if(_pieces.Count == 0 && _underMouse.Count == 0)
            return;
        ClearOutline();
        _pieces.Clear();
        _onMap.Clear();
        _underMouse.Clear();
        _panelHover = 0;
        _pressedOn = 0;
        _pressedPiece = null;
        _lastFullScan = -10000;
        _lastScan = DateTime.Now.AddSeconds(-1.7); // a moment later, when it's really gone
    }

    // Not picking: only which pieces are still there. Their names and boxes are most of the work, and only picking needs them.
    private void Scan(bool details = true)
    {
        if(details)
        {
            _pieces.Clear();
            _lastFullScan = Environment.TickCount64;
        }
        _onMap.Clear();
        _lastScan = DateTime.Now;

        var world = SceneWorld.Instance();
        if(world == null)
            return;

        var root = (SceneObject*)world;
        int guard = 0;
        var stack = new Stack<nint>();

        // The world's own siblings, and everything under the world (Ktisis walks both)
        var sib = root->NextSiblingObject;
        while(sib != null && sib != root && guard++ < 200000)
        {
            stack.Push((nint)sib);
            sib = sib->NextSiblingObject;
        }
        PushChildren(root, stack);

        while(stack.Count > 0 && guard++ < 200000)
        {
            var obj = (SceneObject*)stack.Pop();
            if(obj == null)
                continue;

            if(obj->GetObjectType() == GameObjectType.BgObject)
            {
                var bg = (BrioBgObjectEx*)obj;
                var handle = bg->ModelResourceHandle;
                if(handle != null && _onMap.Add((nint)obj) && details)
                {
                    var path = handle->FileName.ToString();
                    if(!string.IsNullOrEmpty(path))
                    {
                        var piece = new Piece((nint)obj, path, ((SceneBgObject*)obj)->Position);
                        ReadBox(ref piece);
                        _pieces.Add(piece);
                    }
                }
            }

            PushChildren(obj, stack);
        }

        ScanEventObjects(details);

        // Anything in your scene the map dropped: stop touching it.
        foreach(var map in _worldObjects.MapObjects)
            map.StillOnMap = _onMap.Contains(map.Address);
    }

    private bool _loggedEvents;

    /// <summary>
    /// Event objects (seasonal decorations like a big event tree, and other placed things):
    /// they're listed with players and NPCs, not with the map, and can use either kind of model.
    /// </summary>
    private void ScanEventObjects(bool details)
    {
        int found = 0;
        foreach(var o in _objectTable)
        {
            if(o is null || o.Address == 0)
                continue;
            var go = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address;
            var kind = go->ObjectKind;
            if(kind is not (FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.EventObj
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.AreaObject
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.HousingEventObject
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.ReactionEventObject
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Aetheryte))
                continue;

            var draw = (SceneObject*)go->DrawObject;
            if(draw == null)
                continue;
            nint addr = (nint)draw;
            if(_onMap.Contains(addr))
                continue; // already found as a map piece
            if(!details)
            {
                if(draw->GetObjectType() == GameObjectType.CharacterBase || (draw->GetObjectType() == GameObjectType.BgObject && ((BrioBgObjectEx*)draw)->ModelResourceHandle != null))
                    _onMap.Add(addr);
                continue;
            }

            string path;
            if(draw->GetObjectType() == GameObjectType.BgObject && ((BrioBgObjectEx*)draw)->ModelResourceHandle != null)
                path = ((BrioBgObjectEx*)draw)->ModelResourceHandle->FileName.ToString();
            else if(draw->GetObjectType() == GameObjectType.CharacterBase)
                path = $"eobj:{go->BaseId}";
            else
                continue;

            string name = o.Name.TextValue;
            if(string.IsNullOrWhiteSpace(name))
                name = $"Event object {go->BaseId}";

            _onMap.Add(addr);
            var ev = new Piece(addr, path, (Vector3)draw->Position, (nint)go, name);
            ReadBox(ref ev);
            _pieces.Add(ev);
            found++;
            if(!_loggedEvents)
                Brio.Log.Debug($"[Map objects] Event object: {name} ({kind}, {path})");
        }
        if(found > 0)
            _loggedEvents = true;
    }

    private static void PushChildren(SceneObject* obj, Stack<nint> stack)
    {
        var first = obj->ChildObject;
        if(first == null || first == obj)
            return;
        var cur = first;
        int guard = 0;
        do
        {
            stack.Push((nint)cur);
            cur = cur->NextSiblingObject;
        }
        while(cur != null && cur != first && cur != obj && guard++ < 100000);
    }

    /// <summary>For loading a saved scene: the same piece of this map (same model, same spot).</summary>
    public Found? FindOnMap(string path, Vector3 mapPosition)
    {
        // A scene asks for all its pieces at once: one look at the map is enough for that.
        if(Environment.TickCount64 - _lastFullScan > 250)
            Scan();
        foreach(var p in _pieces)
            if(p.Path == path && Vector3.DistanceSquared(p.Position, mapPosition) < 0.0025f)
                return new Found(p.Address, p.Game, p.Name);
        return null;
    }

    private void OnUpdate(IFramework _)
    {
        try
        {
            if(!_gPoseService.IsGPosing)
                return;
            bool anyInScene = false;
            foreach(var _m in _worldObjects.MapObjects) { anyInScene = true; break; }
            if((_picking || anyInScene) && (DateTime.Now - _lastScan).TotalSeconds > 2)
                Scan(_picking);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Map objects] Reading the map failed, so picking was turned off.");
            Picking = false;
        }
    }

    // ---------- The dots ----------

    private void OnDraw()
    {
        if(_whatsThisPending)
        {
            try { RunWhatsThis(); }
            catch(Exception ex) { _whatsThisPending = false; Brio.Log.Warning(ex, "[Map objects] What's this failed."); }
        }
        if(!_picking)
            return;
        try
        {
            if(!_gPoseService.IsGPosing)
            {
                Picking = false;
                return;
            }
            if(global::Brio.UI.UIManager.HiddenWithGame)
                return;

            DrawPanel();

            // Measured from exactly where the picture is drawn from (your current camera view).
            if(CameraEye() is not { } camPos)
                return;

            var draw = ImGui.GetBackgroundDrawList();
            var mouse = ImGui.GetMousePos();
            bool overWindow = ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive();
            // While you're turning or moving the camera, don't hunt for things under the mouse.
            bool dragging = global::Brio.Game.Input.WorldMouse.LeftDragging || global::Brio.Game.Input.WorldMouse.Looking; // (ImGui never hears about buttons that aren't on a window)
            overWindow |= dragging;

            Piece? hovered = null;
            float hoveredDist = float.MaxValue;

            foreach(var p in _pieces)
            {
                float dist = p.DistanceFrom(camPos);
                if(dist > Range)
                    continue;
                if(_worldObjects.HasMapObject(p.Address) || _worldObjects.IsSpawnedByBrio(p.Address))
                    continue;
                if(!_gameGui.WorldToScreen(p.Position, out var screen, out bool inView) || !inView)
                    continue;

                if(!ShowDots)
                    continue;
                float r = float.Lerp(6f, 3f, Math.Clamp(dist / Range, 0f, 1f));
                bool hover = !overWindow && Vector2.Distance(mouse, screen) <= r + 5f;
                if(hover && dist < hoveredDist)
                {
                    hovered = p;
                    hoveredDist = dist;
                }

                var col = ImGui.GetColorU32(new Vector4(0.45f, 0.95f, 0.6f, 0.9f));
                draw.AddNgonFilled(screen, r, col, 4);
                draw.AddNgon(screen, r + 1f, 0xFF000000, 4, 1.5f);
            }

            // No dot under the mouse: whatever piece of the map the mouse is over.
            int cycleCount = 0;
            if(hovered is null && !overWindow)
            {
                var under = PieceUnderMouse(mouse, camPos);
                if(under is { } u)
                {
                    // Alt + mouse wheel: step through everything under the mouse (overlapping pieces).
                    cycleCount = _underMouse.Count;
                    if(Vector2.Distance(mouse, _cycleAt) > 8f)
                        _cycleIndex = -1; // moved somewhere else: start over
                    var io = ImGui.GetIO();
                    if(io.KeyAlt && cycleCount > 1)
                    {
                        ImGui.SetNextFrameWantCaptureMouse(true); // the wheel is ours while Alt is held (no zooming)
                        if(io.MouseWheel != 0)
                        {
                            if(_cycleIndex < 0)
                            {
                                _cycleIndex = Math.Max(0, _underMouse.FindIndex(x => x.Piece.Address == u.Address));
                                _cycleAt = mouse;
                            }
                            _cycleIndex = ((_cycleIndex + (io.MouseWheel < 0 ? 1 : -1)) % cycleCount + cycleCount) % cycleCount;
                        }
                    }
                    if(_cycleIndex >= 0 && _cycleIndex < cycleCount)
                        u = _underMouse[_cycleIndex].Piece;
                    hovered = u;
                    hoveredDist = u.DistanceFrom(camPos);
                }
            }

            if(hovered is { } h)
            {
                bool inScene = _worldObjects.HasMapObject(h.Address) || _worldObjects.IsSpawnedByBrio(h.Address);
                SetOutline(h.Address);
                // The game keeps the mouse (so dragging still turns the camera): we only act on a quick click.
                using(Dalamud.Interface.Utility.Raii.ImRaii.Tooltip())
                {
                    ImGui.TextUnformatted(h.Name ?? NiceName(h.Path));
                    if(h.Game != 0)
                        ImGui.TextDisabled("Event object");
                    ImGui.TextDisabled($"{hoveredDist:0.0}y away");
                    ImGui.TextDisabled(inScene ? "Already in your scene. Click: select it" : "Click: add it to your scene\nShift+click: hide it");
                    if(cycleCount > 1)
                    {
                        int at = _cycleIndex >= 0 ? _cycleIndex + 1 : Math.Max(1, _underMouse.FindIndex(x => x.Piece.Address == h.Address) + 1);
                        ImGui.TextColored(new Vector4(1f, 0.85f, 0.4f, 1f), $"Hold Alt + scroll: {cycleCount} things overlap here ({at}/{cycleCount})");
                    }
                }

                if(!overWindow && global::Brio.Game.Input.WorldMouse.LeftPressed)
                {
                    _pressedOn = h.Address;
                    _pressedPiece = h;
                    _pressedInScene = inScene;
                    _pressedShift = ImGui.GetIO().KeyShift;
                }
            }
            else
            {
                if(_panelHover != 0)
                    SetOutline(_panelHover);
                else
                    ClearOutline();
                if(!overWindow && global::Brio.Game.Input.WorldMouse.LeftPressed)
                {
                    _pressedOn = 0;
                    _pressedPiece = null;
                }
            }
            // A quick click (press and let go without dragging) picks what you pressed on, even if
            // the game moved things in between (clicking something targetable targets it too).
            if(global::Brio.Game.Input.WorldMouse.LeftReleased)
            {
                if(_pressedOn != 0 && _pressedPiece is { } piece && global::Brio.Game.Input.WorldMouse.LeftClicked)
                    Pick(piece, _pressedInScene, _pressedShift);
                _pressedOn = 0;
                _pressedPiece = null;
            }

            if(ImGui.IsKeyPressed(ImGuiKey.Escape))
                Picking = false;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Map objects] Picking map pieces failed, so it was turned off.");
            _picking = false;
            _outlined = 0;
        }
    }

    private void Pick(Piece piece, bool inScene, bool hide)
    {
        ClearOutline();
        var what = piece.Name ?? NiceName(piece.Path);
        _framework.RunOnFrameworkThread(() =>
        {
            try
            {
                if(inScene)
                {
                    _worldObjects.SelectByAddress(piece.Address);
                    return;
                }
                var added = _worldObjects.AddMapObject(piece.Address, piece.Path, hide, gameObject: piece.Game, name: piece.Name);
                if(added is null)
                    Brio.Log.Warning($"[Map objects] Couldn't add {what} ({piece.Path}) to the scene (already in it?).");
                else
                    Brio.Log.Information($"[Map objects] Added {what} ({piece.Path}){(piece.Game != 0 ? " (event object)" : "")}.");
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, $"[Map objects] Adding {what} ({piece.Path}) to the scene failed.");
            }
        });
    }

    /// <summary>Where the game's active camera is looking from right now.</summary>
    private static Vector3? CameraEye()
    {
        var camMgr = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        if(camMgr == null)
            return null;
        var cam = camMgr->GetActiveCamera();
        if(cam == null)
            return null;
        var vp = ImGui.GetMainViewport();
        var ray = cam->CameraBase.SceneCamera.ScreenPointToRay(vp.Pos + vp.Size / 2);
        Vector3 eye = ray.Origin;
        return float.IsNaN(eye.X) ? null : eye;
    }

    /// <summary>
    /// The piece of the map under the mouse: the game's own "does this ray hit your box" test
    /// for each piece, stopped at the first wall the ray hits (so nothing behind a wall gets
    /// picked). When boxes overlap, the smallest one wins: the lamp, not the whole street.
    /// </summary>
    private Piece? PieceUnderMouse(Vector2 mouse, Vector3 camPos)
    {
        var camMgr = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        if(camMgr == null)
            return null;
        var cam = camMgr->GetActiveCamera();
        if(cam == null)
            return null;

        var ray = cam->CameraBase.SceneCamera.ScreenPointToRay(mouse);
        Vector3 origin = ray.Origin;
        Vector3 dir = ray.Direction;
        if(dir.LengthSquared() < 0.5f)
            return null;

        float wall = float.MaxValue;
        if(FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(ray.Origin, ray.Direction, out var hit))
            wall = Vector3.Distance(origin, hit.Point);

        Piece? best = null;
        float bestSize = float.MaxValue;
        var hits = new List<(Piece Piece, float Dist)>();

        foreach(var p in _pieces)
        {
            if(p.DistanceFrom(camPos) > Range)
                continue;
            if(((SceneObject*)p.Address)->GetObjectType() == GameObjectType.BgObject)
            {
                var bg = (BrioBgObjectEx*)p.Address;
                if(bg->ModelResourceHandle == null || bg->ModelResourceHandle->LoadState != 7)
                    continue; // not loaded yet: asking for its box would crash
                if(bg->Transparency == 255 && !_worldObjects.HasMapObject(p.Address))
                    continue; // invisible
            }

            var draw = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)p.Address;
            if(!draw->IsVisible)
                continue; // hidden by the game or BillyDrop

            var testRay = ray;
            FFXIVClientStructs.FFXIV.Common.Math.Vector3 entry;
            if(!draw->HitTestBounds(&testRay, &entry))
                continue;
            if(Vector3.Distance(origin, entry) > wall + 0.5f)
                continue; // behind the wall the mouse is on

            FFXIVClientStructs.FFXIV.Common.Math.AxisAlignedBounds box;
            draw->ComputeAxisAlignedBounds(&box);
            Vector3 size = (Vector3)box.Max - (Vector3)box.Min;
            if(size.X > 150f || size.Y > 150f || size.Z > 150f)
                continue; // whole chunks of ground and sky
            float boxSize = Math.Max(size.X, 0.1f) * Math.Max(size.Y, 0.1f) * Math.Max(size.Z, 0.1f);
            hits.Add((p, Vector3.Distance(origin, entry)));
            if(boxSize < bestSize)
            {
                bestSize = boxSize;
                best = p;
            }
        }

        // Everything the mouse points through, closest first (for the list in the panel).
        hits.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        _underMouse.Clear();
        foreach(var h in hits)
            if(_underMouse.Count < 10)
                _underMouse.Add(h);
        return best;
    }

    private readonly List<(Piece Piece, float Dist)> _underMouse = [];
    private int _cycleIndex = -1;  // Alt + wheel: which of the pieces under the mouse is picked
    private Vector2 _cycleAt;
    private nint _panelHover; // a row in the "Under your mouse" list you're hovering

    private void DrawUnderMouseList()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Under your mouse");
        ImGui.SameLine();
        ImGui.TextDisabled("(closest first, when pieces overlap)");
        _panelHover = 0;
        if(_underMouse.Count == 0)
        {
            ImGui.TextDisabled("Point at something on the map.");
            return;
        }
        int row = 0;
        foreach(var (piece, dist) in _underMouse)
        {
            bool inScene = _worldObjects.HasMapObject(piece.Address) || _worldObjects.IsSpawnedByBrio(piece.Address);
            using(Dalamud.Interface.Utility.Raii.ImRaii.PushId($"under_{row++}"))
            {
                if(inScene)
                {
                    if(ImGui.SmallButton("Select"))
                        Pick(piece, true, false);
                }
                else
                {
                    if(ImGui.SmallButton("Add"))
                        Pick(piece, false, false);
                    if(ImGui.IsItemHovered()) _panelHover = piece.Address;
                    ImGui.SameLine();
                    if(ImGui.SmallButton("Hide"))
                        Pick(piece, false, true);
                }
                if(ImGui.IsItemHovered()) _panelHover = piece.Address;
                ImGui.SameLine();
                ImGui.TextUnformatted($"{piece.Name ?? NiceName(piece.Path)}");
                if(ImGui.IsItemHovered())
                {
                    _panelHover = piece.Address;
                    ImGui.SetTooltip(piece.Path);
                }
                ImGui.SameLine();
                ImGui.TextDisabled($"{dist:0.0}y{(inScene ? " (in your scene)" : "")}");
            }
        }
        ImGui.TextDisabled("Hover a row to outline that piece.");
    }

    // ---------- /brio whatsthis: what's under the mouse, everything (for tracking down things we can't pick) ----------

    private bool _whatsThisPending;

    /// <summary>On the next frame, lists everything under the mouse (map, event objects, NPCs...) to chat and the log.</summary>
    public void WhatsThis() => _whatsThisPending = true;

    private void RunWhatsThis()
    {
        _whatsThisPending = false;
        var lines = new List<(float Dist, string Text)>();
        var camMgr = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var cam = camMgr == null ? null : camMgr->GetActiveCamera();
        if(cam == null)
        {
            Print("[BillyBrio] What's this: no camera.");
            return;
        }
        var ray = cam->CameraBase.SceneCamera.ScreenPointToRay(ImGui.GetMousePos());
        Vector3 origin = ray.Origin, dir = Vector3.Normalize(ray.Direction);

        float wall = -1;
        if(FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(ray.Origin, ray.Direction, out var hit))
            wall = Vector3.Distance(origin, hit.Point);

        // How far a point is from the mouse's line, and how far along it.
        (float off, float along) Near(Vector3 p)
        {
            float t = Vector3.Dot(p - origin, dir);
            return (Vector3.Distance(p, origin + dir * Math.Max(t, 0)), t);
        }

        bool BoxHit(nint addr, out float d)
        {
            d = -1;
            var o = (SceneObject*)addr;
            var type = o->GetObjectType();
            if(type == GameObjectType.BgObject)
            {
                var bg = (BrioBgObjectEx*)addr;
                if(bg->ModelResourceHandle == null || bg->ModelResourceHandle->LoadState != 7)
                    return false;
            }
            else if(type != GameObjectType.CharacterBase)
                return false;
            var r = ray;
            FFXIVClientStructs.FFXIV.Common.Math.Vector3 entry;
            if(!((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)addr)->HitTestBounds(&r, &entry))
                return false;
            d = Vector3.Distance(origin, entry);
            return true;
        }

        // 1) Everything in the map's tree, any type
        var world = SceneWorld.Instance();
        if(world != null)
        {
            var stack = new Stack<nint>();
            var root = (SceneObject*)world;
            var sib = root->NextSiblingObject;
            int guard = 0;
            while(sib != null && sib != root && guard++ < 200000) { stack.Push((nint)sib); sib = sib->NextSiblingObject; }
            PushChildren(root, stack);
            while(stack.Count > 0 && guard++ < 300000)
            {
                var o = (SceneObject*)stack.Pop();
                if(o == null) continue;
                PushChildren(o, stack);
                var type = o->GetObjectType();
                Vector3 pos = o->Position;
                var (off, along) = Near(pos);
                bool boxHit = BoxHit((nint)o, out float bd);
                if(!boxHit && (off > 4f || along < 0 || along > 150f))
                    continue;
                string what = type.ToString();
                if(type == GameObjectType.BgObject && ((BrioBgObjectEx*)o)->ModelResourceHandle != null)
                    what += " " + ((BrioBgObjectEx*)o)->ModelResourceHandle->FileName.ToString();
                string seen = _onMap.Contains((nint)o) ? "picker sees it" : "picker DOESN'T see it";
                lines.Add((boxHit ? bd : along, $"map tree: {what} | {(boxHit ? $"mouse hits its box at {bd:0.0}" : $"{off:0.0} from mouse line, {along:0.0} away")} | {seen}"));
            }
        }

        // 2) Everything in the object list (players, NPCs, event objects...)
        foreach(var obj in _objectTable)
        {
            if(obj is null || obj.Address == 0) continue;
            var go = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            var draw = (SceneObject*)go->DrawObject;
            Vector3 pos = draw != null ? (Vector3)draw->Position : (Vector3)go->Position;
            var (off, along) = Near(pos);
            float bd = 0;
            bool boxHit = draw != null && BoxHit((nint)draw, out bd);
            if(!boxHit && (off > 6f || along < 0 || along > 150f))
                continue;
            string dtype = draw == null ? "no model" : draw->GetObjectType().ToString();
            string seen = draw != null && _onMap.Contains((nint)draw) ? "picker sees it" : "picker DOESN'T see it";
            lines.Add((boxHit ? bd : along, $"object list: {go->ObjectKind} \"{obj.Name.TextValue}\" id {go->BaseId} | model: {dtype} | {(boxHit ? $"mouse hits its box at {bd:0.0}" : $"{off:0.0} from mouse line, {along:0.0} away")} | {seen}"));
        }

        lines.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        Print($"[BillyBrio] What's this: {lines.Count} things near your mouse{(wall >= 0 ? $" (the first wall is {wall:0.0} away)" : "")}. Closest first:");
        int n = 0;
        foreach(var l in lines)
        {
            Brio.Log.Information($"[Map objects] {l.Text}");
            if(n++ < 12)
                Print("  " + l.Text);
        }
        if(lines.Count > 12)
            Print($"  ...and {lines.Count - 12} more in the log.");
    }

    private static void Print(string text)
    {
        Brio.Log.Information(text);
        global::Brio.Game.Chat.CommandHandlerService.PrintToChat?.Invoke(text);
    }

    private void DrawPanel()
    {
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(new Vector2(vp.WorkPos.X + vp.WorkSize.X / 2, vp.WorkPos.Y + 40), ImGuiCond.Appearing, new Vector2(0.5f, 0));
        if(ImGui.Begin("Pick from the map###billybrio_map_pick", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing))
        {
            ImGui.TextUnformatted("Point at anything on the map (or a dot) and click to add it to your scene.");
            ImGui.TextDisabled("Shift+click hides it right away. Pieces already in your scene get selected.\nThings overlapping? Hold Alt and scroll to step through them.\nEverything goes back when you leave GPose.");
            bool dots = ShowDots;
            if(ImBrio.Checkbox("Show dots###map_pick_dots", ref dots))
                ShowDots = dots;
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("A dot on every piece near you. Handy for small or hidden things the mouse can't easily point at.");
            ImGui.SameLine();
            float range = Range;
            ImGui.SetNextItemWidth(200 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
            if(ImBrio.FillSlider("How far###map_pick_range", ref range, 5f, 100f, "%.0f y"))
                Range = range;
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Only pieces within this distance of your camera (where you're looking from right now) can be picked.\nMove the camera closer to narrow it down.");
            ImGui.SameLine();
            if(ImGui.Button("Look again###map_pick_rescan"))
                _lastScan = DateTime.MinValue;
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Reads the map again (if something new loaded in).");
            ImGui.SameLine();
            if(ImGui.Button("Done###map_pick_done"))
                Picking = false;
            ImGui.TextDisabled($"{_pieces.Count} map pieces here");
            DrawUnderMouseList();
        }
        ImGui.End();
    }

    private static string NiceName(string path)
    {
        try
        {
            var info = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(path);
            if(info != null && !string.IsNullOrEmpty(info.Name))
                return info.Name;
        }
        catch { }
        return System.IO.Path.GetFileNameWithoutExtension(path);
    }

    private nint _outlinedGame;

    private void SetOutline(nint address)
    {
        if(_outlined == address)
            return;
        ClearOutline();
        if(!_onMap.Contains(address))
            return;
        nint game = 0;
        foreach(var p in _pieces)
            if(p.Address == address) { game = p.Game; break; }

        if(((SceneObject*)address)->GetObjectType() == GameObjectType.BgObject)
            ((BrioBgObjectEx*)address)->HighlightFlags = 0x43; // yellow
        else if(game != 0)
            ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)game)->Highlight(FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectHighlightColor.Yellow);
        _outlined = address;
        _outlinedGame = game;
    }

    private void ClearOutline()
    {
        if(_outlined != 0 && _onMap.Contains(_outlined))
        {
            if(((SceneObject*)_outlined)->GetObjectType() == GameObjectType.BgObject)
                ((BrioBgObjectEx*)_outlined)->HighlightFlags = 0x03;
            else if(_outlinedGame != 0)
                ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)_outlinedGame)->Highlight(FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectHighlightColor.None);
        }
        _outlined = 0;
        _outlinedGame = 0;
    }

    public override void Dispose()
    {
        ClearOutline();
        _framework.Update -= OnUpdate;
        _pluginInterface.UiBuilder.Draw -= OnDraw;
        if(Instance == this)
            Instance = null;
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
