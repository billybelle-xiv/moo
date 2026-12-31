using Brio.Config;
using Brio.Resources;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using SharpYaml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Brio.UI.Windows;

/// <summary>
/// BillyBrio's own popup:
///  - "Everything BillyBrio adds" guide, shown once, the very first time someone opens BillyBrio.
///  - "What's new", shown once after each update (when the top changelog version changes).
/// The text lives in Resources/Embedded/BillyBrio/billybrio.yaml.
/// </summary>
public class BillyBrioWindow : Window
{
    public class GuideSection
    {
        public string Title { get; set; } = "";
        public string Icon { get; set; } = "";
        public string Group { get; set; } = "";       // a heading above it, on the first topic of a group
        public string Intro { get; set; } = "";       // what it is, in one sentence
        public bool Early { get; set; }               // brand new: shows a warning
        public List<string> Show { get; set; } = [];  // buttons, see GuideActions
        public List<string> Steps { get; set; } = []; // the quick way to use it
        public List<string> Items { get; set; } = []; // everything else
    }

    public class ChangelogRelease
    {
        public string Version { get; set; } = "";
        public string Date { get; set; } = "";
        public string Tagline { get; set; } = "";
        public bool Testing { get; set; } // BillyBrio: a test build (only people who opted into testing get it)
        public List<string> Items { get; set; } = [];
    }

    public class BillyBrioFile
    {
        public List<GuideSection> Guide { get; set; } = [];
        public List<ChangelogRelease> Changelog { get; set; } = [];
    }

    // Dark text means a light colorway: deeper colors there.
    private static bool LightWindow { get { var t = ImGui.GetStyle().Colors[(int)ImGuiCol.Text]; return t.X + t.Y + t.Z < 1.4f; } }

    private static Vector4 Pink => LightWindow ? new(0.80f, 0.20f, 0.48f, 1f) : new(1f, 0.55f, 0.8f, 1f);
    private static Vector4 Mint => LightWindow ? new(0.10f, 0.52f, 0.32f, 1f) : new(0.5f, 0.95f, 0.7f, 1f);
    private static Vector4 Yellow => LightWindow ? new(0.62f, 0.34f, 0.10f, 1f) : new(1f, 0.85f, 0.4f, 1f);
    private static Vector4 Soft => LightWindow ? new(0.42f, 0.36f, 0.44f, 1f) : new(0.78f, 0.78f, 0.88f, 1f);
    private static Vector4 Orange => LightWindow ? new(0.78f, 0.36f, 0.04f, 1f) : new(1f, 0.66f, 0.30f, 1f);
    private static readonly Vector4 PinkButton = new(0.93f, 0.42f, 0.66f, 0.55f);

    private readonly ConfigurationService _configService;
    private readonly UpdateWindow _brioChangelogWindow;
    private BillyBrioFile? _file;
    private string _since = ""; // the version you had before this update
    private int _tab; // 0 what's new, 1 guide, 2 all updates

    public BillyBrioWindow(ConfigurationService configService, UpdateWindow brioChangelogWindow)
        : base($"Welcome to {Brio.Name}!###billybrio_window", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking)
    {
        Namespace = "billybrio_window_namespace";
        _configService = configService;
        _brioChangelogWindow = brioChangelogWindow;

        Size = new Vector2(660, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 320), MaximumSize = new Vector2(1600, 2000) };
    }

    private BillyBrioFile File => _file ??= Load();

    public string LatestVersion => File.Changelog.Count > 0 ? File.Changelog[0].Version : "";

    private static BillyBrioFile Load()
    {
        try
        {
            using var stream = ResourceProvider.Instance.GetRawResourceStream("BillyBrio.billybrio.yaml");
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var options = new YamlSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = YamlIgnoreCondition.WhenReading,
            };
            return YamlSerializer.Deserialize<BillyBrioFile>(reader.ReadToEnd(), options) ?? new BillyBrioFile();
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't read the BillyBrio guide/changelog.");
            return new BillyBrioFile();
        }
    }

    /// <summary>Called when the main window opens: pops up the guide (first time ever) or what's new (after an update).</summary>
    public void ShowIfNeeded()
    {
        var config = _configService.Configuration;
        var latest = LatestVersion;

        if(!config.BillyBrioGuideSeen)
        {
            config.BillyBrioGuideSeen = true;
            config.BillyBrioLastSeenVersion = latest; // the guide already covers everything
            _configService.ApplyChange();
            OpenOn(1);
        }
        else if(!string.IsNullOrEmpty(latest) && config.BillyBrioLastSeenVersion != latest)
        {
            _since = config.BillyBrioLastSeenVersion;
            config.BillyBrioLastSeenVersion = latest;
            _configService.ApplyChange();
            OpenOn(0);
        }
    }

    public void OpenOn(int tab)
    {
        _tab = tab;
        WindowName = tab == 1 ? $"Welcome to {Brio.Name}!###billybrio_window" : $"{Brio.Name}: what's new###billybrio_window";
        IsOpen = true;
    }

    public void ToggleWhatsNew()
    {
        if(IsOpen)
            IsOpen = false;
        else
            OpenOn(0);
    }

    public override void PreDraw()
    {
        var size = Size ?? new Vector2(660, 660);
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + ((display - size * ImGuiHelpers.GlobalScale) / 2), ImGuiCond.Appearing);
        base.PreDraw();
    }

    public override void Draw()
    {
        string[] tabs = [" What's new ", " Guide ", " All updates "];
        ImBrio.ButtonSelectorStrip("billybrio_tabs", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref _tab, tabs);
        ImGui.Spacing();

        bool reports = global::Brio.Services.ProblemReport.Ready;
        float footer = (ImGui.GetFrameHeightWithSpacing() * (reports ? 2f : 1f)) + ImGui.GetStyle().ItemSpacing.Y;
        using(var child = ImRaii.Child("###billybrio_body", new Vector2(0, -footer), false))
        {
            if(child.Success)
            {
                switch(_tab)
                {
                    case 0: DrawWhatsNew(); break;
                    case 1: DrawGuide(); break;
                    default: DrawAllUpdates(); break;
                }
            }
        }

        if(reports)
        {
            float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
            using(ImRaii.PushColor(ImGuiCol.Button, PinkButton))
            using(ImRaii.PushColor(ImGuiCol.ButtonHovered, PinkButton with { W = 0.85f }))
            using(ImRaii.PushColor(ImGuiCol.ButtonActive, PinkButton with { W = 1f }))
            {
                if(ImGui.Button("Report a problem###billybrio_report", new Vector2(half, 0)))
                    UIManager.Instance.ShowReportWindow(false);
                ImGui.SameLine();
                if(ImGui.Button("Suggest something###billybrio_suggest", new Vector2(half, 0)))
                    UIManager.Instance.ShowReportWindow(true);
            }
        }

        if(ImGui.Button("Got it!", new Vector2(140 * ImGuiHelpers.GlobalScale, 0)))
            IsOpen = false;

        ImGui.SameLine();
        if(ImGui.Button("Original Brio changelog"))
            _brioChangelogWindow.Toggle();
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("The changelog from the regular Brio that BillyBrio is built on.");

        // Optional helper plugin, only mentioned while it's missing.
        if(!global::Brio.Game.World.CustomResolutionLink.IsInstalled)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Optional:");
            ImGui.SameLine();
            global::Brio.Game.World.FlatBackgroundRenderer.DrawGetCustomResolutionButton("billybrio_popup_cres", "Get Custom Resolution for sharper PNGs");
        }
    }

    private void DrawWhatsNew()
    {
        if(File.Changelog.Count == 0)
        {
            ImGui.TextColored(Soft, "No changelog yet.");
            return;
        }

        // Skipped a version? Then everything since the one you had.
        int until = _since.Length == 0 ? 1 : File.Changelog.FindIndex(r => r.Version == _since);
        for(int i = 0; i < Math.Clamp(until, 1, 5); i++)
        {
            if(i > 0)
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
            }
            DrawRelease(File.Changelog[i], i == 0);
        }

        ImGui.Spacing();
        ImGui.TextColored(Soft, "New here, or can't find something? The Guide tab has a button that takes you to every feature.");
    }

    private void DrawAllUpdates()
    {
        for(int i = 0; i < File.Changelog.Count; i++)
        {
            DrawRelease(File.Changelog[i], i == 0);
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
        }
    }

    private static void DrawRelease(ChangelogRelease release, bool isLatest)
    {
        ImGui.TextColored(isLatest ? Mint : Yellow, $"v{release.Version}");
        ImGui.SameLine();
        ImGui.TextColored(Soft, $"  {release.Date}");
        if(release.Testing)
        {
            ImGui.SameLine();
            ImGui.TextColored(Yellow, "  (test build)");
        }
        if(!string.IsNullOrEmpty(release.Tagline))
            ImGui.TextColored(Pink, release.Tagline);
        ImGui.Spacing();

        foreach(var item in release.Items)
            Bullet(item);
    }

    private string _search = "";
    private readonly HashSet<string> _open = [];

    private void DrawGuide()
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Pink, $"Hi! {Brio.Name} is for posing, lighting and photographing your character in GPose.");
        ImGui.TextColored(Soft, "Browse whatever looks fun, in any order. The pink buttons open a feature or make it glow, and never change your scene.");
        if(!GuideActions.InGPose)
            ImGui.TextColored(Yellow, "You're not in GPose yet. Type /gpose in chat and the buttons wake up.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        bool searching = _search.Length > 0;
        ImGui.SetNextItemWidth(searching ? ImGui.GetContentRegionAvail().X - (60f * ImGuiHelpers.GlobalScale) : -1);
        ImGui.InputTextWithHint("###guide_search", "What are you looking for? (snow, GIF, hair, lights...)", ref _search, 60);
        if(searching)
        {
            ImGui.SameLine();
            if(ImGui.Button("Clear###guide_clear", new Vector2(-1, 0)))
                _search = "";
        }

        var words = _search.Trim();
        int shown = 0;
        foreach(var section in File.Guide)
        {
            if(words.Length > 0 && !Matches(section, words))
                continue;
            shown++;
            if(words.Length == 0 && section.Group.Length > 0)
            {
                ImGui.Spacing();
                ImBrio.SeparatorText(section.Group);
            }
            DrawTopic(section, words);
        }
        if(shown == 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(Soft, "Nothing found. Try a shorter word.");
        }
    }

    private static bool Matches(GuideSection section, string words)
    {
        bool Has(string text) => text.Contains(words, StringComparison.OrdinalIgnoreCase);
        return Has(section.Title) || Has(section.Intro) || section.Steps.Exists(Has) || section.Items.Exists(Has);
    }

    // One topic: what it is, a button that takes you there, and the rest folded away.
    private void DrawTopic(GuideSection section, string words)
    {
        float unit = ImGuiHelpers.GlobalScale, pad = 9f * unit;
        var start = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        var dl = ImGui.GetWindowDrawList();
        dl.ChannelsSplit(2);
        dl.ChannelsSetCurrent(1);

        ImGui.Dummy(new Vector2(0, pad * 0.5f));
        ImGui.Indent(pad);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width - (pad * 2f));
        using(ImRaii.PushId(section.Title))
        {
            if(Enum.TryParse<FontAwesomeIcon>(section.Icon, true, out var icon))
            {
                float x = ImGui.GetCursorPosX();
                using(ImRaii.PushColor(ImGuiCol.Text, Pink))
                    ImBrio.Icon(icon);
                ImGui.SameLine();
                ImGui.SetCursorPosX(x + (28f * unit)); // every title starts at the same spot
            }
            ImGui.TextColored(Yellow, section.Title);
            if(section.Early)
            {
                ImGui.SameLine();
                ImGui.TextColored(Orange, "(early version, has bugs)");
            }
            if(section.Intro.Length > 0)
                ImGui.TextUnformatted(section.Intro);

            foreach(var id in section.Show)
            {
                if(GuideActions.Find(id) is not { } go)
                    continue;
                using(ImRaii.Disabled(go.NeedsGPose && !GuideActions.InGPose))
                using(ImRaii.PushColor(ImGuiCol.Button, PinkButton))
                using(ImRaii.PushColor(ImGuiCol.ButtonHovered, PinkButton with { W = 0.85f }))
                using(ImRaii.PushColor(ImGuiCol.ButtonActive, PinkButton with { W = 1f }))
                    if(ImGui.Button($"{go.Label}###go_{id}"))
                        go.Go();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(go.NeedsGPose && !GuideActions.InGPose ? "Works in GPose. Type /gpose in chat first." : go.Tip);
                ImGui.SameLine();
            }

            bool wasOpen = _open.Contains(section.Title);
            if(ImGui.Button(wasOpen ? "Close###more" : "How it works###more"))
            {
                if(wasOpen)
                    _open.Remove(section.Title);
                else
                    _open.Add(section.Title);
            }

            // Searching: only the lines with your word in them.
            if(!wasOpen && words.Length > 0)
            {
                foreach(var text in section.Steps)
                    if(text.Contains(words, StringComparison.OrdinalIgnoreCase))
                        Point(text);
                foreach(var text in section.Items)
                    if(text.Contains(words, StringComparison.OrdinalIgnoreCase))
                        Point(text);
            }
            if(wasOpen)
            {
                ImGui.Spacing();
                for(int i = 0; i < section.Steps.Count; i++)
                    Numbered(i + 1, section.Steps[i]);
                if(section.Items.Count > 0)
                {
                    ImGui.Spacing();
                    ImGui.TextColored(Pink, "Good to know");
                    foreach(var item in section.Items)
                        Point(item);
                }
            }
        }
        ImGui.PopTextWrapPos();
        ImGui.Unindent(pad);
        ImGui.Dummy(new Vector2(0, pad * 0.5f));

        var end = new Vector2(start.X + width, ImGui.GetItemRectMax().Y);
        dl.ChannelsSetCurrent(0);
        dl.AddRectFilled(start, end, ImGui.GetColorU32(ImGuiCol.FrameBg), 9f * unit);
        dl.ChannelsMerge();
        ImGui.Spacing();
    }

    private static void Numbered(int number, string text)
    {
        float x = ImGui.GetCursorPosX();
        ImGui.TextColored(Pink, $"{number}.");
        ImGui.SameLine();
        ImGui.SetCursorPosX(x + (22f * ImGuiHelpers.GlobalScale));
        ImGui.TextUnformatted(text);
    }

    // "Name: what it does" gets its name in color, on a line of its own when the rest is long.
    private static void Point(string text)
    {
        if(text.StartsWith("WARNING", StringComparison.Ordinal))
        {
            using(ImRaii.PushColor(ImGuiCol.Text, Orange))
                Bullet(text, wrap: false);
            return;
        }
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        if(colon is < 2 or > 62)
        {
            Bullet(text, wrap: false);
            return;
        }
        ImGui.Bullet();
        ImGui.SameLine();
        float x = ImGui.GetCursorPosX();
        ImGui.TextColored(Yellow, text[..colon]);
        ImGui.SetCursorPosX(x);
        var rest = text[(colon + 2)..];
        ImGui.TextUnformatted(char.ToUpperInvariant(rest[0]) + rest[1..]);
    }

    private static void Bullet(string text) => Bullet(text, wrap: true);

    private static void Bullet(string text, bool wrap)
    {
        ImGui.Bullet();
        ImGui.SameLine();
        if(wrap)
            ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(text);
        if(wrap)
            ImGui.PopTextWrapPos();
    }
}
