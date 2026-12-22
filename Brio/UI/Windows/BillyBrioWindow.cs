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
        public List<string> Items { get; set; } = [];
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

    private static readonly Vector4 Pink = new(1f, 0.55f, 0.8f, 1f);
    private static readonly Vector4 Mint = new(0.5f, 0.95f, 0.7f, 1f);
    private static readonly Vector4 Yellow = new(1f, 0.85f, 0.4f, 1f);
    private static readonly Vector4 Soft = new(0.78f, 0.78f, 0.88f, 1f);

    private readonly ConfigurationService _configService;
    private readonly UpdateWindow _brioChangelogWindow;
    private BillyBrioFile? _file;
    private int _tab; // 0 what's new, 1 guide, 2 all updates

    public BillyBrioWindow(ConfigurationService configService, UpdateWindow brioChangelogWindow)
        : base($"Welcome to {Brio.Name}!###billybrio_window", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking)
    {
        Namespace = "billybrio_window_namespace";
        _configService = configService;
        _brioChangelogWindow = brioChangelogWindow;

        Size = new Vector2(620, 560);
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
        var size = Size ?? new Vector2(620, 560);
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos((display - size * ImGuiHelpers.GlobalScale) / 2, ImGuiCond.Appearing);
        base.PreDraw();
    }

    public override void Draw()
    {
        string[] tabs = [" What's new ", " Everything BillyBrio adds ", " All updates "];
        ImBrio.ButtonSelectorStrip("billybrio_tabs", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref _tab, tabs);
        ImGui.Spacing();

        float footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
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

        DrawRelease(File.Changelog[0], true);

        ImGui.Spacing();
        ImGui.TextColored(Soft, "Want the full list of everything BillyBrio adds? Check the middle tab!");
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

    private void DrawGuide()
    {
        ImGui.TextColored(Pink, $"Hi! {Brio.Name} is regular Brio plus a bunch of extras.");
        ImGui.TextColored(Soft, "Here's everything it adds, at a glance. You can open this again with the (i) button.");
        ImGui.Spacing();

        foreach(var section in File.Guide)
        {
            ImGui.Spacing();
            if(Enum.TryParse<FontAwesomeIcon>(section.Icon, true, out var icon))
            {
                using(ImRaii.PushColor(ImGuiCol.Text, Yellow))
                    ImBrio.Icon(icon);
                ImGui.SameLine();
            }
            ImGui.TextColored(Yellow, section.Title);
            ImGui.Spacing();

            foreach(var item in section.Items)
                Bullet(item);
        }
    }

    private static void Bullet(string text)
    {
        ImGui.Bullet();
        ImGui.SameLine();
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }
}
