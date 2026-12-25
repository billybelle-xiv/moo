using Brio.Config;
using Brio.Game.GPose;
using Brio.Services;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Windows.Specialized;

/// <summary>BillyBrio: tell Billy what broke, or what you'd love to have. See ProblemReport for where it goes.</summary>
public class ReportWindow : Window
{
    private static readonly Vector4 Pink = new(0.93f, 0.42f, 0.66f, 0.55f);

    // Dark text means a light colorway: a deeper pink there, so the note stays readable.
    private static bool LightWindow { get { var t = ImGui.GetStyle().Colors[(int)ImGuiCol.Text]; return t.X + t.Y + t.Z < 1.4f; } }

    private readonly IDalamudPluginInterface _plugin;
    private readonly IObjectTable _objects;
    private readonly GPoseService _gPose;

    private bool _idea;
    private string _wrong = "", _before = "", _suggestion = "", _name = "";
    private bool _withLog = true;
    private Task<string>? _log;
    private Task<bool>? _sending;
    private bool _sent, _failed;
    private DateTime _lastSent = DateTime.MinValue;

    public ReportWindow(IDalamudPluginInterface plugin, IObjectTable objects, GPoseService gPose)
        : base("Report a problem###billybrio_report_window", ImGuiWindowFlags.NoCollapse)
    {
        Namespace = "billybrio_report_namespace";
        _plugin = plugin;
        _objects = objects;
        _gPose = gPose;
        Size = new Vector2(460, 630);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(340, 300), MaximumSize = new Vector2(1000, 1400) };
        AllowBackgroundBlur = false;
    }

    public void Show(bool idea)
    {
        _idea = idea;
        _sent = _failed = false;
        // Two names, so each popup keeps its own size. Both open tall enough to show the note at the bottom.
        WindowName = idea ? "Suggest something###billybrio_suggest_window" : "Report a problem###billybrio_report_window";
        Size = new Vector2(460, idea ? 415 : 630);
        if(!idea)
            Snapshot();
        IsOpen = true;
        BringToFront();
    }

    // The log as it is right now, read in the background (it can be big).
    private void Snapshot()
    {
        var names = new List<string>();
        foreach(var o in _objects)
            if(o is IPlayerCharacter)
                names.Add(o.Name.TextValue);
        var about = $"BillyBrio {ConfigurationService.s_version}{(_plugin.IsTesting ? " (test build)" : "")}{(_plugin.IsDev ? " (own build)" : "")}\n"
            + $"Dalamud {_plugin.GetDalamudVersion()}, {(Dalamud.Utility.Util.IsWine() ? "Wine" : "Windows")}, "
            + $"{(int)ImGui.GetIO().DisplaySize.X}x{(int)ImGui.GetIO().DisplaySize.Y}, {(_gPose.IsGPosing ? "in GPose" : "not in GPose")}\n\n";
        // pluginConfigs\BillyBrio -> XIVLauncher\dalamud.log
        var path = Path.Combine(_plugin.ConfigDirectory.Parent?.Parent?.FullName ?? "", "dalamud.log");
        var user = Environment.UserName;
        _log = Task.Run(() => about + ProblemReport.Clean(ProblemReport.ReadLog(path), names, user));
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();

        if(_sending is { IsCompleted: true } done)
        {
            _sending = null;
            _sent = done.IsCompletedSuccessfully && done.Result;
            _failed = !_sent;
            if(_sent)
            {
                _lastSent = DateTime.UtcNow;
                _wrong = _before = _suggestion = "";
            }
        }

        if(_sent)
        {
            ImGui.Spacing();
            ImGui.TextWrapped(_idea ? "Sent! Thank you for the idea. I'll take a look when I get the chance." : "Sent! Thank you, that really helps. I'll take a look when I get the chance.");
            ImGui.Spacing();
            if(ImGui.Button("Close", new Vector2(-1, 0)))
                IsOpen = false;
            return;
        }

        using(ImRaii.Disabled(_sending is not null))
        {
            if(_idea)
            {
                Box("What would you love to see in BillyBrio?", "idea", ref _suggestion, 7);
            }
            else
            {
                Box("What went wrong?", "wrong", ref _wrong, 4);
                Box("What were you doing right before? (optional)", "before", ref _before, 3);
                Box("Any suggestions while you're here? (optional)", "idea", ref _suggestion, 2);
            }
            ImGui.TextWrapped("Your name or Discord, in case I have a question (optional)");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputText("###report_name", ref _name, 80);
            ImGui.Spacing();

            if(!_idea)
                DrawLog();
        }

        ImGui.Spacing();
        DrawSend();
        DrawNote();
    }

    // The note at the bottom, with a little cow in front of it so it gets noticed.
    private static void DrawNote()
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        const string note = "Moo! BillyBrio is a one-cow operation, so things move at a grazing pace around here. I'll mosey over to your note when I get the chance, but I might not be able to fix or add everything. Thank you for helping my little plugin grow! <3";
        float size = 21f * ImGuiHelpers.GlobalScale;
        var room = new Vector2(size * 3.2f, size * 3.9f);
        var start = ImGui.GetCursorScreenPos();
        float left = ImGui.GetCursorPosX(), top = ImGui.GetCursorPosY();
        float wrap = MathF.Max(80f, ImGui.GetContentRegionAvail().X - room.X);
        float textHeight = ImGui.CalcTextSize(note, false, wrap).Y;
        float height = MathF.Max(room.Y, textHeight);

        ImBrio.DrawStrawberryCow(ImGui.GetWindowDrawList(), start + new Vector2(size * 1.45f, ((height - room.Y) * 0.5f) + (size * 1.95f)), size, (float)ImGui.GetTime());

        ImGui.SetCursorPos(new Vector2(left + room.X, top + ((height - textHeight) * 0.5f)));
        using(ImRaii.PushColor(ImGuiCol.Text, LightWindow ? new Vector4(0.80f, 0.20f, 0.48f, 1f) : new Vector4(1f, 0.55f, 0.8f, 1f)))
            ImGui.TextWrapped(note);
        ImGui.SetCursorPos(new Vector2(left, top + height));
        ImGui.Dummy(Vector2.One);
    }

    private static void Box(string label, string id, ref string text, int lines)
    {
        ImGui.TextWrapped(label);
        ImGui.InputTextMultiline($"###report_{id}", ref text, 3000, new Vector2(-1, (ImGui.GetTextLineHeight() * lines) + (ImGui.GetStyle().FramePadding.Y * 2f)));
        ImGui.Spacing();
    }

    private void DrawLog()
    {
        ImBrio.Checkbox("Send my BillyBrio log too (helps a lot)###report_log", ref _withLog);
        if(!_withLog)
            return;
        ImGui.TextWrapped("Only BillyBrio's part of the log. Your Windows name and the names of characters around you are taken out.");
        if(!ImGui.CollapsingHeader("See exactly what gets sent###report_preview"))
            return;
        var log = _log is { IsCompletedSuccessfully: true } ready ? ready.Result : "Reading...";
        using var child = ImRaii.Child("###report_log_text", new Vector2(0, 180 * ImGuiHelpers.GlobalScale), true, ImGuiWindowFlags.HorizontalScrollbar);
        if(child.Success)
            ImGui.TextUnformatted(log);
    }

    private void DrawSend()
    {
        if(_failed)
            using(ImRaii.PushColor(ImGuiCol.Text, new Vector4(1f, 0.66f, 0.30f, 1f)))
                ImGui.TextWrapped("That didn't arrive. Check your internet and try again in a bit. What you wrote is still here.");

        double wait = 30 - (DateTime.UtcNow - _lastSent).TotalSeconds;
        bool empty = string.IsNullOrWhiteSpace(_idea ? _suggestion : _wrong);
        bool reading = !_idea && _withLog && _log is { IsCompleted: false };
        using(ImRaii.Disabled(empty || reading || wait > 0 || _sending is not null))
        using(ImRaii.PushColor(ImGuiCol.Button, Pink))
        using(ImRaii.PushColor(ImGuiCol.ButtonHovered, Pink with { W = 0.85f }))
        using(ImRaii.PushColor(ImGuiCol.ButtonActive, Pink with { W = 1f }))
            if(ImGui.Button(_sending is not null ? "Sending...###report_send" : wait > 0 ? $"Send again in {(int)Math.Ceiling(wait)}s###report_send" : "Send###report_send", new Vector2(-1, 0)))
                Send();
    }

    private void Send()
    {
        _failed = false;
        var version = ConfigurationService.s_version;
        var answers = new Dictionary<string, string>
        {
            ["kind"] = $"{(_idea ? "Suggestion" : "Problem")} ({version})",
            ["idea"] = _suggestion.Trim(),
            ["name"] = _name.Trim(),
        };
        if(!_idea)
        {
            answers["wrong"] = _wrong.Trim();
            answers["before"] = _before.Trim();
            answers["log"] = _withLog && _log is { IsCompletedSuccessfully: true } log ? log.Result : "(not sent)";
        }
        _sending = ProblemReport.Send(answers);
    }
}
