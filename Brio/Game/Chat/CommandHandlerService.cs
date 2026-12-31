using Brio.Services;
using Brio.Game.GPose;
using Brio.UI.Controls.Editors;
using Brio.UI;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using System;

namespace Brio.Game.Chat;

public class CommandHandlerService : IDisposable
{
    private const string BillyBrioCommandName = "/bb";
    private const string BrioCommandName = "/brio";
    private const string XATCommandName = "/xat";
    private const string MCDFCommandName = "/mcdf";

    private readonly ICommandManager _commandManager;
    private readonly IChatGui _chatGui;

    /// <summary>BillyBrio: lets other parts of the plugin print a line to chat.</summary>
    public static System.Action<string>? PrintToChat { get; private set; }
    private readonly UIManager _uiManager;
    private readonly Mediator _mediator;

    public CommandHandlerService(ICommandManager commandManager, IChatGui chatGui, UIManager uiManager, Mediator mediator)
    {
        _commandManager = commandManager;
        _chatGui = chatGui;
        PrintToChat = text => _chatGui.Print(text);
        _uiManager = uiManager;
        _mediator = mediator;

        _commandManager.AddHandler(BillyBrioCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggles Brio in GPose or opens the nearby player MCDF saver outside GPose.",
            ShowInHelp = true,
        });
        _commandManager.AddHandler(BrioCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggles the Brio window.",
            ShowInHelp = true,
        });
        _commandManager.AddHandler(XATCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggles the Brio window.",
            ShowInHelp = false,
        });
        _commandManager.AddHandler(MCDFCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggles Brio's MCDF window.",
            ShowInHelp = false,
        });
    }

    private void OnCommand(string command, string arguments)
    {
        arguments = arguments.Trim();

        if(command == BillyBrioCommandName && arguments.Length == 0) // (with a word behind it, it works like /brio)
        {
            if(Brio.TryGetService<GPoseService>(out var gPoseService) && gPoseService.IsGPosing)
                _uiManager.ToggleMainWindow();
            else
                NearbyMcdfSaver.Open();
            return;
        }

        if(command == MCDFCommandName)
        {
            _uiManager.ToggleMCDFWindow();
            return;
        }

        if(arguments.Length == 0)
            arguments = "window";

        var argumentList = arguments.Split(' ', 2);

        switch(argumentList[0].ToLowerInvariant())
        {
            case "window":
                _uiManager.ToggleMainWindow();
                break;

            case "timeline":
                _uiManager.ToggleTimelineWindow();
                break;

            case "settings":
                _uiManager.ToggleSettingsWindow();
                break;

            case "about":
                _uiManager.ToggleWelcomeWindow();
                break;

            case "mcdf":
                _uiManager.ToggleMCDFWindow();
                break;

            case "leftovers":
                if(Brio.TryGetService<global::Brio.Game.Actor.OverworldHideService>(out var hide))
                {
                    int n = hide.LogLeftovers();
                    _chatGui.Print($"[BillyBrio] Wrote {n} visible leftover model(s)/effect(s) to the log (/xllog).");
                }
                break;

            case "whatsthis":
                global::Brio.Game.WorldObjects.MapObjectPicker.Instance?.WhatsThis();
                break;

            case "names":
                if(global::Brio.Game.Actor.HoverNamesService.Instance is { } names)
                {
                    names.Enabled = !names.Enabled;
                    _chatGui.Print(names.Enabled
                        ? "[BillyBrio] Names on hover: on. Point at someone in GPose to see who they are."
                        : "[BillyBrio] Names on hover: off.");
                }
                break;

            case "unlock":
                if(Brio.TryGetService<global::Brio.Game.Camera.VirtualCameraManager>(out var cams))
                {
                    int n = cams.UnlockAll();
                    _chatGui.Print($"[BillyBrio] Unlocked {n} camera(s).");
                }
                break;

            case "paint":
                if(global::Brio.Game.World.TexturePaintService.Instance is { } paint)
                {
                    if(Brio.TryGetService<GPoseService>(out var gpose) && gpose.IsGPosing)
                        paint.Open();
                    else
                        _chatGui.Print("[BillyBrio] BillyBrio Paint only opens in GPose.");
                }
                break;

            case "face":
                {
                    int lines = LogFace();
                    _chatGui.Print($"[BillyBrio] Wrote the selected actor's face info to the log (/xllog), {lines} line(s).");
                }
                break;

            case "mediator":
                _mediator.PrintSubscriberInfo();
                break;

            case "help":
            default:
                PrintHelp();
                break;
        }

    }

    private void PrintHelp()
    {
        _chatGui.Print("Valid Brio Commands Are:");
        _chatGui.Print("<none> - Toggle main Brio window");
        _chatGui.Print("window - Toggle main Brio window");
        _chatGui.Print("settings - Toggle Brio settings window");
        _chatGui.Print("about - Toggle Brio info window");
        _chatGui.Print("timeline - Toggle the timeline");
        _chatGui.Print("mcdf - Toggle the MCDF window");
        _chatGui.Print("paint - Open BillyBrio Paint");
        _chatGui.Print("names - Show who's who when you point at someone in GPose");
        _chatGui.Print("whatsthis - Say what you're pointing at");
        _chatGui.Print("unlock - Take every lock off your cameras");
        _chatGui.Print("help - Print this help prompt");
    }

    /// <summary>BillyBrio: /brio face — which bones are selected, which have edits, and the slider values.</summary>
    private static int LogFace()
    {
        int lines = 0;
        void Line(string text) { Brio.Log.Info("[Face] " + text); lines++; }
        try
        {
            if(!Brio.TryGetService<global::Brio.Entities.EntityManager>(out var entities) || entities.SelectedEntity is not { } entity)
            {
                Line("Nothing selected.");
                return lines;
            }
            if(!entity.TryGetCapability<global::Brio.Capabilities.Posing.PosingCapability>(out var posing, considerParents: true))
            {
                Line($"{(global::Brio.Services.ProblemReport.Who(entity.FriendlyName))}: not a posable actor.");
                return lines;
            }

            Line($"Actor: {(global::Brio.Services.ProblemReport.Who(entity.FriendlyName))}");
            var selected = new System.Collections.Generic.List<string>();
            foreach(var b in posing.SelectedBones)
                selected.Add(b.BoneName);
            if(posing.IsSelectedBone() is { } single && !selected.Contains(single.BoneName))
                selected.Add(single.BoneName);
            Line($"Selected bones ({selected.Count}): {(selected.Count == 0 ? "none" : string.Join(", ", selected))}");

            int edited = 0;
            foreach(var bone in posing.SkeletonPosing.PoseInfo.EditedBones)
            {
                foreach(var stack in bone.Stacks)
                {
                    var t = stack.Transform;
                    Line($"Edited: {bone.Name} (partial {bone.Partial}) move {t.Position.X:0.####},{t.Position.Y:0.####},{t.Position.Z:0.####} turn {t.Rotation.X:0.###},{t.Rotation.Y:0.###},{t.Rotation.Z:0.###},{t.Rotation.W:0.###} scale+ {t.Scale.X:0.###},{t.Scale.Y:0.###},{t.Scale.Z:0.###} propagate {stack.PropagateComponents}");
                }
                edited++;
            }
            if(edited == 0)
                Line("Edited bones: none");

            var weights = global::Brio.Game.Posing.ExpressionSliders.GetAllWeights(posing.SkeletonPosing);
            if(weights is null)
                Line("Expression sliders / mixer: none");
            else
                foreach(var (id, value) in weights)
                    Line($"Slider: {id} = {value:0.##}");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Face] Couldn't write the face info.");
        }
        return lines;
    }

    public void Dispose()
    {
        _commandManager.RemoveHandler(BillyBrioCommandName);
        _commandManager.RemoveHandler(BrioCommandName);
        _commandManager.RemoveHandler(XATCommandName);
        _commandManager.RemoveHandler(MCDFCommandName);
    }
}
