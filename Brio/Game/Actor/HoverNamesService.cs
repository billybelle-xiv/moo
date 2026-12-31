using Brio.Config;
using Brio.Game.GPose;
using Brio.Game.Input;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Numerics;

namespace Brio.Game.Actor;

/// <summary>
/// BillyBrio: who's that? In GPose, with "Show names on hover" on, hovering a player in the
/// world shows their name next to your mouse. And hovering a name in the Nearby Player list
/// marks that player in the world (that one works with the setting off too).
/// Only draws: it never changes anyone or catches clicks (except while you're yoinking people).
/// </summary>
public unsafe class HoverNamesService : IDisposable
{
    public static HoverNamesService? Instance { get; private set; }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly GPoseService _gPoseService;
    private readonly IObjectTable _objectTable;
    private readonly IGameGui _gameGui;
    private readonly ConfigurationService _config;

    private static readonly System.Collections.Generic.HashSet<nint> s_measured = [];
    private static nint s_listHighlight;
    private static int s_listHighlightFrame = -10;

    /// <summary>The player under the mouse in the world this frame (0 = nobody).</summary>
    public static nint WorldHovered { get; private set; }

    /// <summary>Clicking people in the world yoinks them (see <see cref="YoinkService"/>).</summary>
    public static bool Yoinking { get; set; }
    private static nint s_pressedOn;
    private static ulong s_pressedId;

    public HoverNamesService(IDalamudPluginInterface pluginInterface, GPoseService gPoseService, IObjectTable objectTable, IGameGui gameGui, ConfigurationService config)
    {
        _pluginInterface = pluginInterface;
        _gPoseService = gPoseService;
        _objectTable = objectTable;
        _gameGui = gameGui;
        _config = config;
        _pluginInterface.UiBuilder.Draw += OnDraw;
        Instance = this;
    }

    public bool Enabled
    {
        get => _config.Configuration.Interface.HoverNames;
        set
        {
            _config.Configuration.Interface.HoverNames = value;
            _config.ApplyChange();
        }
    }

    /// <summary>Called by the Nearby Player list for the row under the mouse.</summary>
    public static void HighlightFromList(nint address)
    {
        s_listHighlight = address;
        s_listHighlightFrame = ImGui.GetFrameCount();
    }

    private void OnDraw()
    {
        WorldHovered = 0;
        try
        {
            if(!_gPoseService.IsGPosing)
            {
                Yoinking = false;
                return;
            }
            if(global::Brio.UI.UIManager.HiddenWithGame)
                return;

            var draw = ImGui.GetBackgroundDrawList();

            // Hovering a name in the list: mark them in the world.
            if(s_listHighlight != 0 && ImGui.GetFrameCount() - s_listHighlightFrame <= 1)
            {
                var p = FindPlayer(s_listHighlight);
                if(p is not null)
                    DrawMarker(draw, p, ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.2f, 1f)), showName: true);
            }

            if(Yoinking)
            {
                YoinkUnderMouse(draw);
                return;
            }

            // (Not over a window: a popup like the Nearby Player list being open is fine.)
            if(!Enabled || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive())
                return;

            var hovered = PlayerUnderMouse(ImGui.GetMousePos());
            if(hovered is null)
                return;

            WorldHovered = hovered.Address;
            DrawMarker(draw, hovered, ImGui.GetColorU32(new Vector4(0.6f, 0.85f, 1f, 1f)), showName: false);
            DrawTag(draw, ImGui.GetMousePos() + new Vector2(18, 14), hovered);
        }
        catch(Exception ex)
        {
            // Never let a name tag take anything down: turn it off and say why.
            Brio.Log.Warning(ex, "[Names] Showing names on hover failed, so it's been turned off.");
            if(Enabled)
                Enabled = false;
            Yoinking = false;
        }
    }

    private void YoinkUnderMouse(ImDrawListPtr draw)
    {
        var yoink = YoinkService.Instance;
        if(yoink is null || !yoink.Available)
        {
            Yoinking = false;
            return;
        }

        // With the Yoink window open, its button switches this on and off: no note, and a right-click doesn't end it.
        bool pinned = global::Brio.UI.Windows.Specialized.YoinkWindow.Instance is { IsOpen: true };
        if(!pinned)
        {
            var viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(new Vector2(viewport.WorkPos.X + viewport.WorkSize.X / 2, viewport.WorkPos.Y + 40), ImGuiCond.Appearing, new Vector2(0.5f, 0));
            if(ImGui.Begin("Yoink###billybrio_yoink", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing))
            {
                ImGui.TextUnformatted("Click someone to grab them exactly as they are.");
                ImGui.TextDisabled(yoink.Busy ? "Yoinking..." : "Dragging still turns the camera. Right-click when you're done.");
                if(ImGui.Button("Done###yoink_done"))
                    Yoinking = false;
            }
            ImGui.End();
        }

        var mouse = ImGui.GetMousePos();
        if(ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive())
        {
            s_pressedOn = 0;
            return;
        }

        // Right-click ends it, but holding it turns the camera.
        // (WorldMouse: ImGui never hears about clicks that aren't on a window.)
        if(!pinned && WorldMouse.RightClicked)
        {
            Yoinking = false;
            return;
        }

        bool turning = WorldMouse.Looking || WorldMouse.LeftDragging;
        var hovered = turning ? null : PlayerUnderMouse(mouse, yoink);
        if(hovered is not null)
        {
            WorldHovered = hovered.Address;
            DrawMarker(draw, hovered, ImGui.GetColorU32(new Vector4(1f, 0.6f, 0.85f, 1f)), showName: false);
            DrawTag(draw, mouse + new Vector2(18, 14), hovered, "Click to yoink"); // so it never looks like just the names
        }

        if(WorldMouse.LeftPressed)
        {
            s_pressedOn = hovered?.Address ?? 0;
            s_pressedId = hovered?.GameObjectId ?? 0;
        }
        // A quick click, not a drag. They're looked up again: people come and go.
        if(WorldMouse.LeftReleased)
        {
            if(s_pressedOn != 0 && WorldMouse.LeftClicked && FindPlayer(s_pressedOn) is { } person && person.GameObjectId == s_pressedId)
                yoink.Yoink(person);
            s_pressedOn = 0;
        }
    }

    private ICharacter? FindPlayer(nint address)
    {
        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
            if(_objectTable[i] is ICharacter p && p.Address == address)
                return p;
        return null;
    }

    private bool TryBody(ICharacter player, out Vector2 feet, out Vector2 head)
    {
        feet = head = default;
        var go = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)player.Address;
        var pos = player.Position;
        float height = Math.Clamp(go->Height, 1.0f, 3.5f); // fallback: the game's rough size

        // Better: measure them. The highest bone of their body (their head, as posed right now)
        // plus a little room for hair and ears.
        if(go->DrawObject != null && go->DrawObject->Object.GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
        {
            var chara = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)go->DrawObject;
            pos = (Vector3)chara->DrawObject.Object.Position;
            if(TopOfBody(chara, out float top) && top > pos.Y + 0.2f)
                height = (top - pos.Y) * 1.12f;
            if(s_measured.Add(player.Address))
                Brio.Log.Debug($"[Names] Measured {(global::Brio.Services.ProblemReport.Who(player.Name.TextValue))}: {height:0.00} m tall (game size {go->Height:0.00}).");
        }

        bool a = _gameGui.WorldToScreen(pos, out feet, out bool inViewA);
        bool b = _gameGui.WorldToScreen(pos + new Vector3(0, height, 0), out head, out bool inViewB);
        return a && b && (inViewA || inViewB);
    }

    private static bool TopOfBody(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase* chara, out float top)
    {
        top = float.MinValue;
        var skel = chara->Skeleton;
        if(skel == null || skel->PartialSkeletonCount < 1 || skel->PartialSkeletons == null)
            return false;
        var pose = skel->PartialSkeletons[0].GetHavokPose(0); // the body
        if(pose == null || pose->Skeleton == null)
            return false;
        // Same placement BillyDrop uses to measure characters: the model's own position,
        // turn and size (times the character's height scale).
        var brioBase = (global::Brio.Game.Actor.Interop.BrioCharacterBase*)chara;
        float scaleFactor = brioBase->ScaleFactor;
        if(scaleFactor <= 0.01f || float.IsNaN(scaleFactor) || scaleFactor > 10f)
            scaleFactor = 1f;
        var model = global::Brio.Core.NumericsExtensions.ToMatrix(new global::Brio.Core.Transform
        {
            Position = (Vector3)chara->DrawObject.Object.Position,
            Rotation = (Quaternion)chara->DrawObject.Object.Rotation,
            Scale = (Vector3)chara->DrawObject.Object.Scale * scaleFactor,
        });
        int count = pose->Skeleton->Bones.Length;
        for(int i = 0; i < count; i++)
        {
            global::Brio.Core.Transform t = pose->AccessBoneModelSpace(i, FFXIVClientStructs.Havok.Animation.Rig.hkaPose.PropagateOrNot.DontPropagate);
            float y = Vector3.Transform(t.Position, model).Y;
            if(!float.IsNaN(y) && !float.IsInfinity(y) && y > top)
                top = y;
        }
        return top > float.MinValue;
    }

    private ICharacter? PlayerUnderMouse(Vector2 mouse, YoinkService? forYoink = null)
    {
        var local = _objectTable.LocalPlayer;
        ICharacter? best = null;
        float bestSize = 0;

        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
        {
            if(_objectTable[i] is not ICharacter player)
                continue;
            if(forYoink is null ? player is not IPlayerCharacter : !forYoink.CanYoink(player) || forYoink.IsYoinked(player))
                continue;
            if(local is not null && player.Address == local.Address)
                continue;
            if(!TryBody(player, out var feet, out var head))
                continue;

            float tall = Vector2.Distance(feet, head);
            if(tall < 6)
                continue; // too far away to point at
            float halfWidth = Math.Max(6f, tall * 0.18f);
            if(DistanceToSegment(mouse, feet, head) > halfWidth)
                continue;

            // Several people under the mouse: the biggest on screen is the closest.
            // (Reading a name is slow, so only for someone who's actually under the mouse.)
            if(tall > bestSize && !string.IsNullOrWhiteSpace(player.Name.TextValue))
            {
                bestSize = tall;
                best = player;
            }
        }
        return best;
    }

    private void DrawMarker(ImDrawListPtr draw, ICharacter player, uint color, bool showName)
    {
        if(!TryBody(player, out var feet, out var head))
            return;
        float tall = Vector2.Distance(feet, head);
        float w = Math.Max(6f, tall * 0.22f);
        var min = new Vector2(Math.Min(feet.X, head.X) - w, Math.Min(feet.Y, head.Y));
        var max = new Vector2(Math.Max(feet.X, head.X) + w, Math.Max(feet.Y, head.Y));

        // Corner brackets around them
        float c = Math.Max(5f, w * 0.6f);
        draw.AddLine(min, min + new Vector2(c, 0), color, 2f);
        draw.AddLine(min, min + new Vector2(0, c), color, 2f);
        draw.AddLine(new Vector2(max.X, min.Y), new Vector2(max.X - c, min.Y), color, 2f);
        draw.AddLine(new Vector2(max.X, min.Y), new Vector2(max.X, min.Y + c), color, 2f);
        draw.AddLine(new Vector2(min.X, max.Y), new Vector2(min.X + c, max.Y), color, 2f);
        draw.AddLine(new Vector2(min.X, max.Y), new Vector2(min.X, max.Y - c), color, 2f);
        draw.AddLine(max, max - new Vector2(c, 0), color, 2f);
        draw.AddLine(max, max - new Vector2(0, c), color, 2f);

        if(showName)
        {
            var size = ImGui.CalcTextSize(player.Name.TextValue);
            DrawTag(draw, new Vector2((min.X + max.X) / 2 - size.X / 2 - 6, min.Y - size.Y - 14), player);
        }
    }

    private static void DrawTag(ImDrawListPtr draw, Vector2 at, ICharacter player, string hint = "")
    {
        string name = player.Name.TextValue;
        string world = string.Empty;
        try { world = (player as IPlayerCharacter)?.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty; }
        catch { /* the world name is only a nice-to-have */ }

        var nameSize = ImGui.CalcTextSize(name);
        var worldSize = world.Length > 0 ? ImGui.CalcTextSize(world) : Vector2.Zero;
        var hintSize = hint.Length > 0 ? ImGui.CalcTextSize(hint) : Vector2.Zero;
        var pad = new Vector2(6, 4);
        var size = new Vector2(Math.Max(Math.Max(nameSize.X, worldSize.X), hintSize.X), nameSize.Y + worldSize.Y + hintSize.Y) + pad * 2;

        draw.AddRectFilled(at, at + size, ImGui.GetColorU32(new Vector4(0.08f, 0.06f, 0.1f, 0.85f)), 5f);
        draw.AddText(at + pad, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), name);
        if(world.Length > 0)
            draw.AddText(at + pad + new Vector2(0, nameSize.Y), ImGui.GetColorU32(new Vector4(0.7f, 0.7f, 0.8f, 1f)), world);
        if(hint.Length > 0)
            draw.AddText(at + pad + new Vector2(0, nameSize.Y + worldSize.Y), ImGui.GetColorU32(new Vector4(1f, 0.6f, 0.85f, 1f)), hint);
    }

    private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        float len = ab.LengthSquared();
        if(len < 0.0001f)
            return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / len, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }

    public void Dispose()
    {
        _pluginInterface.UiBuilder.Draw -= OnDraw;
        if(Instance == this)
            Instance = null;
    }
}
