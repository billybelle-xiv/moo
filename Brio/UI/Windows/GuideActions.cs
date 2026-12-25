using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Entities.World;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Brio.UI.Windows;

/// <summary>What the guide's buttons do: they open the thing, or make it glow where it is. Nothing gets changed.</summary>
public static class GuideActions
{
    public sealed record Entry(string Label, string Tip, Action Go, bool NeedsGPose = true);

    public static bool InGPose => Brio.TryGetService<GPoseService>(out var gpose) && gpose.IsGPosing;

    private static readonly Dictionary<string, Entry> s_entries = new()
    {
        ["pose"] = new("Show me", "Selects your character, so the posing buttons and sliders show up on the main window.", () => PickActor("pose")),
        ["overlay"] = new("Open the posing dots", "Shows a dot on every bone. Click one and drag.", () => { PickActor("pose"); if(!UIManager.IsOverlayWindowOpen) UIManager.Instance.ToggleOverlayWindow(); }),
        ["shot"] = new("Show me", "The camera button on the main window will glow.", () => Glow("shot")),
        ["folder"] = new("Open my screenshots", "Opens the folder they're saved in.", () => FlatBackgroundRenderer.OpenFolder(FlatBackgroundRenderer.TransparentPngFolder), false),
        ["drop"] = new("Show me", "Selects BillyDrop, so its settings show up on the main window.", () => Pick(BillydropEntity.FixedId, "drop")),
        ["particles"] = new("Show me", "Selects Particles, so the looks and sliders show up on the main window.", () => Pick(ParticlesEntity.FixedId, "particles")),
        ["clips"] = new("Open Clips", "Opens the window for videos, GIFs and camera moves.", () => { Glow("clips"); UIManager.Instance.ShowClipWindow(); }),
        ["frame"] = new("Show me", "The crop button on the main window will glow.", () => Glow("frame")),
        ["spawn"] = new("Show me", "The plus button on the main window will glow.", () => Glow("spawn")),
        ["animation"] = new("Open animations", "Selects your character and opens Animation Control.", () => { PickActor("pose"); UIManager.Instance.ShowActionTimelineWindow(); }),
        ["stoptime"] = new("Stop time button", "The stopwatch on the main window will glow.", () => Glow("stoptime")),
        ["paint"] = new("Open Paint", "Selects your character and opens BillyBrio Paint.", () => { PickActor("pose"); TexturePaintService.Instance?.Open(); }),
        ["lights"] = new("Show me", "Selects Entities and opens Lights: color schemes, camera filter, BillyBloom and more.", () => Pick("worldObjectsContainer", "lights")),
        ["bloom"] = new("Show me", "Selects Entities and opens BillyBloom under Lights.", () => Pick("worldObjectsContainer", "bloom")),
        ["filter"] = new("Camera filter", "Selects Entities and opens the camera filter under Lights.", () => Pick("worldObjectsContainer", "filter")),
        ["search"] = new("Show me", "The search box and the pin button will glow.", () => Glow("search")),
        ["camera"] = new("Show me", "Selects your camera, so its settings show up on the main window.", PickCamera),
        ["project"] = new("Show me", "The Project button on the main window will glow.", () => Glow("project")),
        ["autosaves"] = new("Open auto-saves", "Opens the list of scenes saved for you.", () => UIManager.Instance.ShowAutoSaveWindow()),
        ["look"] = new("Pick a colorway", "Opens Settings on the Look tab.", () => UIManager.Instance.ShowSettingsWindow(0), false),
        ["keys"] = new("Open hotkeys", "Opens Settings on the Input tab.", () => UIManager.Instance.ShowSettingsWindow(5), false),
        ["report"] = new("Report a problem", "Tell Billy what broke. No account needed.", () => UIManager.Instance.ShowReportWindow(false), false),
        ["suggest"] = new("Suggest something", "Tell Billy what you'd love to have. No account needed.", () => UIManager.Instance.ShowReportWindow(true), false),
        ["settings"] = new("Open settings", "Opens Settings.", () => UIManager.Instance.ShowSettingsWindow(1), false),
    };

    public static Entry? Find(string id) => s_entries.GetValueOrDefault(id);

    private static void Glow(string id)
    {
        UIManager.Instance.ShowMainWindow();
        Spotlight.Show(id);
    }

    private static void Pick(EntityId id, string glow)
    {
        Glow(glow);
        if(Brio.TryGetService<EntityManager>(out var entities) && entities.TryGetEntity(id, out _))
            entities.SetSelectedEntity(id);
    }

    private static void PickActor(string glow)
    {
        Glow(glow);
        if(!Brio.TryGetService<EntityManager>(out var entities) || entities.SelectedEntity is ActorEntity)
            return;
        if(entities.TryGetAllActors().FirstOrDefault(a => a.IsAttached) is { } actor)
            entities.SetSelectedEntity(actor.Id);
    }

    private static void PickCamera()
    {
        Glow("camera");
        if(Brio.TryGetService<EntityManager>(out var entities) && VirtualCameraManager.Instance?.GetDefaultCamera() is { } camera)
            entities.SetSelectedEntity(camera.Id);
    }
}
