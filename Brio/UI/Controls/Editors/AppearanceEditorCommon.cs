using Brio.Capabilities.Actor;
using Brio.Game.Actor.Appearance;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

public static class AppearanceEditorCommon
{
    // Helpers for color handling (Thank you Ny, from https://github.com/Ottermandias/Glamourer/blob/0a9693daea99f79c44b2a69e1bfb006573a721a0/Glamourer/Interop/Material/MaterialValueManager.cs#L43-L53)

    // TODO Move this to MathHelpers or something (Ken)
    private static Vector4 Square(Vector4 value) => new(Square(value.X), Square(value.Y), Square(value.Z), Square(value.W));
    private static Vector3 Square(Vector3 value) => new(Square(value.X), Square(value.Y), Square(value.Z));
    private static float Square(float value) => value < 0 ? -value * value : value * value;

    private static Vector4 Root(Vector4 value) => new(Root(value.X), Root(value.Y), Root(value.Z), Root(value.W));
    private static Vector3 Root(Vector3 value) => new(Root(value.X), Root(value.Y), Root(value.Z));
    private static float Root(float value) => value < 0 ? -MathF.Sqrt(-value) : MathF.Sqrt(value);

    //

    private static readonly NpcSelector _globalNpcSelector = new("global_npc_selector");

    private const string _collectionLabel = "Collection";
    private const string _collectionLabelDesign = "Design";
    private const string _collectionLabelProfile = "Profile";

    private static float _lableWidth => ImGui.CalcTextSize(_collectionLabel).X - (44 * ImGuiHelpers.GlobalScale) + 110;

    //

    private static string _search = "";

    private static bool _isCollectionsOpen = false;
    private static bool _isDesignsOpen = false;
    private static Dictionary<Guid, string>? _collections = [];

    // ---------- BillyBrio: Glamourer designs by folder ----------

    private static Dictionary<Guid, string>? _designFolders;
    private static DesignFolder? _designTree;
    private static (object?, object?) _designTreeOf;

    private sealed class DesignFolder
    {
        public readonly SortedDictionary<string, DesignFolder> Folders = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string Name, Guid Id)> Designs = [];
    }

    private static string FolderOf(string path)
    {
        int i = path.LastIndexOf('/');
        return i > 0 ? path[..i] : "";
    }

    /// <summary>
    /// Glamourer keeps each design's folder path ("Folder/Sub/Name") in sort_order.json in its
    /// config folder. Empty if it can't be found (then the list is just flat, as before).
    /// </summary>
    private static Dictionary<Guid, string> LoadGlamourerFolders()
    {
        var result = new Dictionary<Guid, string>();
        try
        {
            if(!Brio.TryGetService<Dalamud.Plugin.IDalamudPluginInterface>(out var pluginInterface))
                return result;
            var configs = pluginInterface.ConfigDirectory.Parent;
            if(configs is null)
                return result;
            var glam = System.IO.Path.Combine(configs.FullName, "Glamourer");
            var file = System.IO.Path.Combine(glam, "sort_order.json");
            if(!System.IO.File.Exists(file))
                return LoadGlamourerFoldersNew(glam);
            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(file));
            if(!doc.RootElement.TryGetProperty("Data", out var data) || data.ValueKind != System.Text.Json.JsonValueKind.Object)
                return result;
            foreach(var entry in data.EnumerateObject())
            {
                if(Guid.TryParse(entry.Name, out var id) && entry.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    result[id] = entry.Value.GetString() ?? "";
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't read Glamourer's design folders.");
        }
        return result;
    }

    // Newer Glamourer: each design file says its own folder ("FileSystemFolder"), and
    // design_filesystem/organization.json can give folders a different display name.
    // Design files are only re-read when they change.
    private static readonly Dictionary<string, (DateTime Time, Guid Id, string Folder, string Name)> s_designFileCache = [];

    private static Dictionary<Guid, string> LoadGlamourerFoldersNew(string glam)
    {
        var result = new Dictionary<Guid, string>();
        var dir = System.IO.Path.Combine(glam, "designs");
        if(!System.IO.Directory.Exists(dir))
            return result;

        var display = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var org = System.IO.Path.Combine(glam, "design_filesystem", "organization.json");
            if(System.IO.File.Exists(org))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(org));
                if(doc.RootElement.TryGetProperty("Folders", out var folders) && folders.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach(var f in folders.EnumerateObject())
                    {
                        if(f.Value.ValueKind == System.Text.Json.JsonValueKind.Object
                            && f.Value.TryGetProperty("DisplayName", out var dn)
                            && dn.ValueKind == System.Text.Json.JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(dn.GetString()))
                            display[f.Name] = dn.GetString()!;
                    }
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't read Glamourer's folder names.");
        }

        var seen = new HashSet<string>();
        foreach(var path in System.IO.Directory.EnumerateFiles(dir, "*.json"))
        {
            seen.Add(path);
            try
            {
                var time = System.IO.File.GetLastWriteTimeUtc(path);
                if(!s_designFileCache.TryGetValue(path, out var entry) || entry.Time != time)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllBytes(path));
                    var root = doc.RootElement;
                    Guid id = Guid.Empty;
                    if(root.TryGetProperty("Identifier", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                        Guid.TryParse(idEl.GetString(), out id);
                    string folder = root.TryGetProperty("FileSystemFolder", out var fEl) && fEl.ValueKind == System.Text.Json.JsonValueKind.String ? fEl.GetString() ?? "" : "";
                    string name = root.TryGetProperty("Name", out var nEl) && nEl.ValueKind == System.Text.Json.JsonValueKind.String ? nEl.GetString() ?? "" : "";
                    entry = (time, id, folder, name);
                    s_designFileCache[path] = entry;
                }
                if(entry.Id == Guid.Empty || entry.Folder.Length == 0)
                    continue;

                // Each folder level shown by its display name, if it has one.
                var parts = entry.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var shown = new string[parts.Length];
                for(int i = 0; i < parts.Length; i++)
                {
                    var full = string.Join('/', parts, 0, i + 1);
                    shown[i] = display.TryGetValue(full, out var dn) ? dn : parts[i];
                }
                result[entry.Id] = string.Join('/', shown) + "/" + (entry.Name.Length > 0 ? entry.Name : entry.Id.ToString());
            }
            catch(Exception ex)
            {
                Brio.Log.Debug(ex, $"[BillyBrio] Couldn't read Glamourer design {System.IO.Path.GetFileName(path)}.");
            }
        }
        foreach(var gone in s_designFileCache.Keys.Where(k => !seen.Contains(k)).ToList())
            s_designFileCache.Remove(gone);
        return result;
    }

    private static DesignFolder BuildDesignTree(Dictionary<Guid, string> designs, Dictionary<Guid, string> paths)
    {
        var root = new DesignFolder();
        foreach(var (id, name) in designs)
        {
            var folder = root;
            if(paths.TryGetValue(id, out var path))
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for(int i = 0; i < parts.Length - 1; i++)
                {
                    if(!folder.Folders.TryGetValue(parts[i], out var sub))
                        folder.Folders[parts[i]] = sub = new DesignFolder();
                    folder = sub;
                }
            }
            folder.Designs.Add((name, id));
        }
        return root;
    }

    private static void DrawDesignFolder(DesignFolder folder, ActorAppearanceCapability capability)
    {
        foreach(var (name, sub) in folder.Folders)
        {
            using var id = ImRaii.PushId(name);
            using var node = ImRaii.TreeNode($"{name}###folder");
            if(node.Success)
                DrawDesignFolder(sub, capability);
        }
        foreach(var (name, designId) in folder.Designs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            bool isSelected = capability.CurrentDesign.id == designId;
            if(ImGui.Selectable($"{name}###design_{designId}", isSelected))
            {
                capability.CurrentDesign = (name, designId);
                capability.SetDesign(designId);
            }
        }
    }
    private static List<IPCProfileDataTuple> _profiles = [];

    public static void DrawPenumbraCollectionSwitcher(ActorAppearanceCapability capability)
    {
        if(!capability.HasPenumbraIntegration)
            return;

        ImBrio.VerticalPadding(1);

        if(ImBrio.FontIconButton(FontAwesomeIcon.EarthOceania))
        {
            capability.PenumbraService.OpenPenumbra();
        }

        ImBrio.AttachToolTip("Open Penumbra");
        ImGui.SameLine();

        var currentCollection = capability.CurrentCollection;

        ImGui.SetNextItemWidth(_lableWidth * ImGuiHelpers.GlobalScale);

        using(var combo = ImRaii.Combo(_collectionLabel, currentCollection))
        {
            if(combo.Success)
            {
                if(_isCollectionsOpen is false)
                {
                    _isCollectionsOpen = true;
                    _collections = capability.PenumbraService.GetCollections();
                }

                if(ImGui.InputTextWithHint($"###search", "Search", ref _search, 256))
                {
                    _collections = capability.PenumbraService.GetCollections();

                    _collections = _collections
                        ?.Where(collection => collection.Value.Contains(_search, StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(collection => collection.Key, collection => collection.Value);
                }

                foreach(var collection in from col in _collections orderby col.Value ascending select col)
                {
                    bool isSelected = collection.Value.Equals(currentCollection);
                    if(ImGui.Selectable($"{collection.Value}###collection_{collection.Key}", isSelected))
                        capability.SetCollection(collection.Key);
                }
            }
            else if(_isCollectionsOpen)
            {
                _isCollectionsOpen = false;
                _collections = [];
                _search = "";
            }
        }

        ImBrio.AttachToolTip("Apply Penumbra Collection.");

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("actorappearancewidget_reset", FontAwesomeIcon.Undo, 1, "Reset Collection", capability.IsCollectionOverridden))
            capability.ResetCollection();
    }

    public static void DrawGlamourerDesignSwitcher(ActorAppearanceCapability capability)
    {
        if(!capability.HasGlamourerIntegration)
            return;
        ImBrio.VerticalPadding(2);

        if(ImBrio.FontIconButton(FontAwesomeIcon.TheaterMasks))
        {
            capability.GlamourerService.OpenGlamourer();
        }

        ImBrio.AttachToolTip("Open Glamourer");
        ImGui.SameLine();

        var currentDesign = capability.CurrentDesign;

        ImGui.SetNextItemWidth(_lableWidth * ImGuiHelpers.GlobalScale);

        using(ImRaii.Disabled(capability.HasMCDF))
        using(var combo = ImRaii.Combo(_collectionLabelDesign, "Apply Design"))
        {
            if(combo.Success)
            {
                if(_isDesignsOpen == false)
                {
                    _isDesignsOpen = true;
                    _collections = capability.GlamourerService.GetDesignList();
                }

                if(ImGui.InputTextWithHint($"###search", "Search", ref _search, 256))
                {
                    _collections = capability.GlamourerService.GetDesignList();

                    _collections = _collections
                        ?.Where(collection => collection.Value.Contains(_search, StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(collection => collection.Key, collection => collection.Value);
                }

                if(_collections is not null)
                {
                    // BillyBrio: show Glamourer's own folders (flat list while searching).
                    _designFolders ??= LoadGlamourerFolders();
                    if(_search.Length > 0 || _designFolders.Count == 0)
                    {
                        foreach(var collection in from col in _collections orderby col.Value ascending select col)
                        {
                            bool isSelected = capability.CurrentDesign.id == collection.Key;
                            string folder = _designFolders.TryGetValue(collection.Key, out var path) ? FolderOf(path) : "";
                            if(ImGui.Selectable($"{collection.Value}###design_{collection.Key}", isSelected))
                            {
                                capability.CurrentDesign = (collection.Value, collection.Key);
                                capability.SetDesign(collection.Key);
                            }
                            if(folder.Length > 0)
                            {
                                ImGui.SameLine();
                                ImGui.TextDisabled(folder);
                            }
                        }
                    }
                    else
                    {
                        // Sorted into folders once, not again every frame while the list is open.
                        if(_designTree is null || !ReferenceEquals(_designTreeOf.Item1, _collections) || !ReferenceEquals(_designTreeOf.Item2, _designFolders))
                        {
                            _designTree = BuildDesignTree(_collections, _designFolders);
                            _designTreeOf = (_collections, _designFolders);
                        }
                        DrawDesignFolder(_designTree, capability);
                    }
                }
            }
            else if(_isDesignsOpen)
            {
                _isDesignsOpen = false;
                _collections = [];
                _search = "";
                _designFolders = null;
            }
        }

        if(capability.HasMCDF)
            ImBrio.AttachToolTip("Unable to apply Glamourer Design while a MCDF is applied!");
        else
            ImBrio.AttachToolTip("Apply Glamourer Design.");

        ImGui.SameLine();

        using(ImRaii.Disabled(capability.HasMCDF))
            if(ImBrio.FontIconButtonRight("actorappearancewidget_DesignReset", FontAwesomeIcon.Undo, 1, "Reset Design"))
                capability.ResetDesign();

    }

    private static bool _isProfileOpen = false;
    public static void DrawCustomizePlusProfileSwitcher(ActorAppearanceCapability capability)
    {
        if(!capability.HasCustomizePlusIntegration)
            return;

        ImBrio.VerticalPadding(2);

        if(ImGui.Button("C+", new Vector2(25 * ImGuiHelpers.GlobalScale)))
        {
            capability.CustomizePlusService.OpenCustomizePlus();
        }

        ImBrio.AttachToolTip("Open Customize+");
        ImGui.SameLine();

        ImGui.SetNextItemWidth(_lableWidth * ImGuiHelpers.GlobalScale);

        if(capability.SelectedDesign.name is null)
        {
            capability.SetSelectedProfile();
        }

        using(ImRaii.Disabled(capability.HasMCDF))
        using(var combo = ImRaii.Combo(_collectionLabelProfile, capability.SelectedDesign.name!))
        {
            if(combo.Success)
            {
                if(_isProfileOpen == false)
                {
                    _isProfileOpen = true;
                    _profiles = [.. capability.CustomizePlusService.GetProfiles()];

                    _profiles.Add(new IPCProfileDataTuple { Name = "None", UniqueId = Guid.Empty });

                    if(capability.SelectedDesign.id is null)
                        capability.SetSelectedProfile();
                }

                if(ImGui.InputTextWithHint($"###search", "Search", ref _search, 256))
                {
                    _profiles = [.. capability.CustomizePlusService.GetProfiles()];
                    _profiles.Add(new IPCProfileDataTuple { Name = "None", UniqueId = Guid.Empty });

                    _profiles = [.. _profiles.Where(profile => profile.Name.Contains(_search, StringComparison.OrdinalIgnoreCase))];

                    if(capability.SelectedDesign.id is null)
                        capability.SetSelectedProfile();
                }

                if(_profiles is not null)
                {
                    foreach(IPCProfileDataTuple collection in from col in _profiles orderby col.Name ascending select col)
                    {
                        bool isSelected = collection.UniqueId.Equals(capability.CurrentProfile.id);
                        if(ImGui.Selectable($"{collection.Name}###profile_{collection.UniqueId}", isSelected))
                        {
                            capability.ResetProfile();
                            var (_, data) = capability.CustomizePlusService.GetProfile(collection.UniqueId);

                            if(collection.UniqueId == Guid.Empty)
                            {
                                capability.SelectedDesign = ("None", null);
                                capability.SetProfileToNone(true);
                            }
                            else if(string.IsNullOrEmpty(data) == false)
                            {
                                capability.SelectedDesign = (collection.Name, collection.UniqueId);
                                capability.SetProfile(data);
                            }
                        }
                    }
                }
            }
            else if(_isProfileOpen)
            {
                _isProfileOpen = false;
                _profiles = [];
                _search = "";
            }
        }

        if(capability.HasMCDF)
            ImBrio.AttachToolTip("Unable to apply Customize+ profile while a MCDF is applied!");
        else
            ImBrio.AttachToolTip("Apply Customize+ profile.");

        ImGui.SameLine();

        using(ImRaii.Disabled(capability.HasMCDF))
            if(ImBrio.FontIconButtonRight("actorappearancewidget_ProfileReset", FontAwesomeIcon.Undo, 1, "Reset C+ Profile"))
                capability.ResetProfile();
    }

    //
    //

    public static void ResetNPCSelector()
    {
        _globalNpcSelector.Select(null, false);
    }

    public static bool DrawNPCSelector(ActorAppearanceCapability capability, AppearanceImportOptions options)
    {
        _globalNpcSelector.Draw();

        if(_globalNpcSelector.SelectionChanged && _globalNpcSelector.Selected != null)
        {
            _ = capability.SetAppearance(_globalNpcSelector.Selected.Appearance, options, true);
            return true;
        }

        return false;
    }

    public static bool DrawExtendedColor(ref Vector4 color, string id, string label)
    {
        using(ImRaii.PushId($"color_{id}"))
        {
            bool didChange = false;

            var tempColor = Root(color);
            if(ImGui.ColorButton($"{label}###{id}", tempColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
            {
                ImGui.OpenPopup($"{id}_color_popup");
            }

            using(var popup = ImRaii.Popup($"{id}_color_popup"))
            {
                if(popup.Success)
                {
                    bool picked = ImGui.ColorPicker4("###color", ref tempColor);
                    var rgb = new Vector3(tempColor.X, tempColor.Y, tempColor.Z);
                    if(picked)
                        ImBrio.Picking(ImGui.GetID("###color"), rgb);
                    if(ImBrio.RecentColors(ref rgb) || picked)
                    {
                        color = Square(new Vector4(rgb, tempColor.W));
                        didChange = true;
                    }
                }
            }

            return didChange;
        }
    }

    public static bool DrawExtendedColor(ref Vector3 color, string id, string label)
    {
        using(ImRaii.PushId($"color_{id}"))
        {
            bool didChange = false;

            var tempColor = Root(color);
            var tempColor4 = new Vector4(tempColor, 0.0f);
            var flags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.NoAlpha;
            if(ImGui.ColorButton($"{label}###{id}", tempColor4, flags))
            {
                ImGui.OpenPopup($"{id}_color_popup");
            }

            using(var popup = ImRaii.Popup($"{id}_color_popup"))
            {
                if(popup.Success)
                {
                    bool picked = ImGui.ColorPicker3("###color", ref tempColor);
                    if(picked)
                        ImBrio.Picking(ImGui.GetID("###color"), tempColor);
                    if(ImBrio.RecentColors(ref tempColor) || picked)
                    {
                        color = Square(tempColor);
                        didChange = true;
                    }
                }
            }

            return didChange;
        }
    }
}
