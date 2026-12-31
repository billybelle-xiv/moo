using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.MCDF.Game.Services;
using Brio.Services.Models;
using Brio.UI.Controls.Stateless;
using Brio.UI.Entitites;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using System.IO;
using System;
using System.Numerics;

namespace Brio.UI.Windows;

public class ProjectWindow : Window, IDisposable
{
    private readonly ProjectSystem _projectSystem;
    private readonly GPoseService _gPoseService;
    private readonly MCDFService _mCDFService;
    private readonly ITextureProvider _textureProvider;

    static Project? selectedItem;
    private static float InfoPaneWidth => 210 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

    public ProjectWindow(ProjectSystem projectSystem, MCDFService mCDFService, GPoseService gPoseService, ITextureProvider textureProvider) : base($"{Brio.Name} Load project###brio_project_window", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        Namespace = "brio_project_namespace";

        _projectSystem = projectSystem;
        _gPoseService = gPoseService;
        _mCDFService = mCDFService;
        _textureProvider = textureProvider;

        WindowSizeConstraints constraints = new()
        {
            MinimumSize = new(450, 350),
            MaximumSize = new(805, 500)
        };
        this.SizeConstraints = constraints;
        this.AllowBackgroundBlur = false;

        _gPoseService.OnGPoseStateChange += GPoseService_OnGPoseStateChange;
    }

    public override void PreDraw()
    {
        this.Size = new Vector2(440, 500);
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + new Vector2((ImGui.GetIO().DisplaySize.X - (Size!.Value.X * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale)) / 2, (ImGui.GetIO().DisplaySize.Y - (Size!.Value.Y * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale)) / 2), ImGuiCond.Appearing);
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();

        using(ImRaii.Disabled(_mCDFService.IsApplyingMCDF || _mCDFService.IsSavingMCDF))
        {
            DrawLoad();
        }

        if(_mCDFService.IsApplyingMCDF || _mCDFService.IsSavingMCDF)
        {
            EntityHelpers.DrawSpinner();
        }
    }

    bool destroyAll = true;
    bool useRelativeLightPositions = true;
    bool useRelativeWorldObjectPositions = true;
    SceneImportOptions importOptions = SceneImportOptions.All;
    public void DrawLoad()
    {
        if(selectedItem is not null && !_projectSystem.BrioProjects.Projects.Contains(selectedItem))
            selectedItem = null;

        var windowSize = ImGui.GetWindowSize();
        using(var child = ImRaii.Child("###left_pane", new Vector2(windowSize.X - InfoPaneWidth, -1), false, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if(child.Success == false)
                return;

            float entriesPaneHeight = ImBrio.GetRemainingHeight() - (ImBrio.GetLineHeight() * 1) - (ImGui.GetStyle().ItemSpacing.Y * 1);
            float entriesPaneWidth = ImBrio.GetRemainingWidth();
            using(var entriesChild = ImRaii.Child("###entries_pane", new Vector2(entriesPaneWidth, entriesPaneHeight), true))
            {
                if(entriesChild.Success == false)
                    return;

                if(_projectSystem.BrioProjects.Projects.Count == 0)
                {
                    ImGui.TextDisabled("No saved projects yet.");
                    ImGui.TextWrapped("A project stores your current Brio scene.");

                    if(ImBrio.Button("Save current scene as a new project", FontAwesomeIcon.FileCirclePlus, new(ImBrio.GetRemainingWidth(), 0), centerTest: true))
                        ModalManager.Instance.OpenSaveProjectModal();

                    return;
                }

                int x = 0;
                foreach(var item in _projectSystem.BrioProjects.Projects)
                {
                    bool selected = false;

                    if(selectedItem is not null && selectedItem.Equals(item))
                        selected = true;

                    x++;
                    var selected2 = DrawSourceItem(x, item, selected);

                    if(selected2)
                    {
                        selectedItem = item;
                    }
                }
            }

            using(ImRaii.Disabled(selectedItem is null))
            {
                if(ImBrio.Button("Load", FontAwesomeIcon.FileImport, new(120 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0), centerTest: true, tooltip: "Load Project"))
                {
                    _projectSystem.LoadProject(selectedItem!, destroyAll, useRelativeLightPositions, useRelativeWorldObjectPositions, importOptions);
                }

                ImGui.SameLine();
                FileUIHelpers.DrawImportSettingsPopup(ref importOptions, ref destroyAll, ref useRelativeLightPositions, ref useRelativeWorldObjectPositions);
            }
        }

        ImGui.SameLine();

        using(var child = ImRaii.Child("###right_pane", new Vector2(ImBrio.GetRemainingWidth(), -1), false, ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if(child.Success == false)
                return;

            float paneHeight = ImBrio.GetRemainingHeight() - (ImBrio.GetLineHeight() + ImGui.GetStyle().ItemSpacing.Y);

            using(var child2 = ImRaii.Child("###library_info_pane", new Vector2(ImBrio.GetRemainingWidth(), paneHeight), true,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                if(child2.Success == false)
                    return;

                if(selectedItem is not null)
                {
                    DrawPreviewPicture(selectedItem);

                    ImGui.TextWrapped(selectedItem.Name);

                    if(string.IsNullOrEmpty(selectedItem.Location) == false)
                        DrawLocation(selectedItem.Location, wrap: true);

                    if(string.IsNullOrEmpty(selectedItem.Description) == false)
                        ImGui.TextWrapped(selectedItem.Description);
                }
            }
            using(ImRaii.Disabled(selectedItem is null))
            {
                if(ImBrio.HoldButton("proj_delete", "Delete", FontAwesomeIcon.Trash, 1.1f, new(120 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0), centerTest: true, tooltip: "[HOLD]\nDelete Project"))
                {
                    _projectSystem.DeleteProject(selectedItem!);
                    selectedItem = null;
                }
            }
        }

    }

    private void DrawPreviewPicture(Project project)
    {
        if(string.IsNullOrEmpty(project.ImagePath) || !File.Exists(project.ImagePath))
        {
            if(_projectSystem.IsCapturingPreview && project.Equals(_projectSystem.CurrentProject))
                ImGui.TextDisabled("Taking preview picture...");
            else
                ImGui.TextDisabled("No preview picture yet.\nSave the project again to take one.");

            ImGui.Spacing();
            return;
        }

        var picture = _textureProvider.GetFromFile(project.ImagePath).GetWrapOrDefault();
        if(picture is null)
            return;

        float width = ImBrio.GetRemainingWidth();
        // Leave room for the name, location and description underneath.
        float maxHeight = MathF.Max(80, ImBrio.GetRemainingHeight() - (ImBrio.GetLineHeight() * 4));
        float scale = MathF.Min(width / picture.Width, maxHeight / picture.Height);
        var size = new Vector2(picture.Width * scale, picture.Height * scale);

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ((width - size.X) / 2));
        ImGui.Image(picture.Handle, size);
        ImGui.Spacing();
    }

    private static void DrawLocation(string location, bool wrap = false)
    {
        using(ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextDisabled(FontAwesomeIcon.MapMarkerAlt.ToIconString());

        ImGui.SameLine();

        if(wrap)
        {
            using(ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)))
                ImGui.TextWrapped(location);
        }
        else
        {
            ImGui.TextDisabled(location);
        }
    }

    private static bool DrawSourceItem(int id, Project project, bool isSelected)
    {
        bool hasLocation = string.IsNullOrEmpty(project.Location) == false;
        float itemHeight = (ImBrio.GetLineHeight() * (hasLocation ? 4 : 3)) + ImGui.GetStyle().ItemSpacing.Y;

        float itemTop = ImGui.GetCursorPosY();
        bool isSelectedItem = isSelected;
        ImGui.Selectable($"###settings_source_{id}_selectable", ref isSelectedItem, ImGuiSelectableFlags.None, new(ImBrio.GetRemainingWidth(), itemHeight));

        bool isHover = ImGui.IsItemHovered();

        ImGui.SetCursorPosY(itemTop + ImGui.GetStyle().FramePadding.Y);

        ImGui.Text(project.Name ?? "No Name Source");

        if(project.Created.HasValue)
            ImGui.Text($"Created: {project.Created.Value.ToLocalTime():g}");

        if(hasLocation)
            DrawLocation(project.Location!);

        ImGui.Text(project.Description ?? "No Description");

        ImGui.SetCursorPosY(itemTop + itemHeight + ImGui.GetStyle().ItemSpacing.Y);

        ImGui.Separator();

        return isSelectedItem;
    }

    private void GPoseService_OnGPoseStateChange(bool newState)
    {
        if(newState == false)
        {
            this.IsOpen = false;
        }
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= GPoseService_OnGPoseStateChange;

        GC.SuppressFinalize(this);
    }
}
