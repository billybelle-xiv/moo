using Brio.Game.Core;
using Brio.Game.WorldObjects;
using Brio.Resources.Extra;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.UI.Windows;

// BillyBrio: things from places you're not at.
public partial class CatalogWindow
{
    private readonly PlaceCatalog _places;
    private readonly WorldCatalog _worldCatalog; // names and pictures, if you made them
    private readonly CancellationTokenSource _placesStop = new();

    private Task<List<PlaceCatalog.Place>>? _placesTask;
    private Task<PlaceCatalog.World>? _worldTask;
    private Task<List<PlaceCatalog.Piece>>? _piecesTask;
    private volatile float _worldProgress;

    private int _placeMode; // 0 = places, 1 = holidays, 2 = everything
    private string _placeSearch = string.Empty;
    private string _pieceSearch = string.Empty;
    private string _pickedPlace = string.Empty;
    private string _pickedSeason = string.Empty;

    // What the right side shows, only worked out again when something changed.
    private string _pieceGroup = string.Empty; // just one kind, or everything
    private List<(string Name, int Count)> _pieceGroups = [];
    private (object? From, string Search, string Group, int Names) _piecesShownFor;
    private bool _showPictures = true;
    private List<PlaceCatalog.Piece> _piecesShown = [];
    private List<ListRowRef> _pieceRows = [];

    private bool _tryOneByOne = true;
    private IWorldObject? _tried;
    private bool _spawningPiece;

    /// <summary>Opens the Catalog right on Other Places.</summary>
    public void ShowPlaces()
    {
        categorySelection = 4;
        IsOpen = true;
        BringToFront();
    }

    private void DrawPlacesTab()
    {
        ImBrio.ButtonSelectorStrip("places_mode", Vector2.Zero, ref _placeMode,
            _worldCatalog.Available ? ["By place", "By holiday", "Search everywhere", "Catalog the world"] : ["By place", "By holiday", "Search everywhere"]);
        if(_placeMode == 3)
        {
            DrawWorldCatalog();
            return;
        }

        _placesTask ??= Task.Run(_places.ReadPlaces);
        if(!Ready(_placesTask, "Reading the list of places...", () => _placesTask = null))
            return;
        var places = _placesTask.Result;

        if(_placeMode != 0)
        {
            _worldTask ??= Task.Run(() => _worldCatalog.ShippedWorld() ?? _places.ReadWorld(places, p => _worldProgress = p, _placesStop.Token));
            if(!Ready(_worldTask, $"Looking around the whole world (once per session)... {_worldProgress * 100f:0}%", () => _worldTask = null))
                return;
        }

        var height = ImBrio.GetRemainingHeight();
        if(_placeMode == 2)
        {
            using var all = ImRaii.Child("###places_all", new Vector2(0, height), true);
            if(all.Success)
                DrawPieces(_worldTask!.Result.Everything);
            return;
        }

        using(var left = ImRaii.Child("###places_left", new Vector2(ImGui.GetContentRegionAvail().X * 0.36f, height), true))
        {
            if(left.Success)
            {
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("###places_search", _placeMode == 1 ? "Search holidays..." : "Search places...", ref _placeSearch, 128);
                if(_placeMode == 1)
                    DrawSeasonList(_worldTask!.Result.Seasons);
                else
                    DrawPlaceList(places);
            }
        }

        ImGui.SameLine();

        using var right = ImRaii.Child("###places_right", new Vector2(0, height), true);
        if(!right.Success)
            return;

        if(_placeMode == 1)
        {
            var season = _worldTask!.Result.Seasons.Find(s => s.Name == _pickedSeason);
            if(season is null)
                ImGui.TextWrapped("Pick a holiday to see everything it puts up around the world.");
            else
                DrawPieces(season.Pieces);
        }
        else if(_piecesTask is null)
            ImGui.TextWrapped("Pick a place to see what stands there. You don't have to be there, or have been there.");
        else if(Ready(_piecesTask, "Looking around...", () => { _piecesTask = null; _pickedPlace = string.Empty; }))
            DrawPieces(_piecesTask.Result);
    }

    private static bool Ready(Task task, string waiting, Action again)
    {
        if(task.IsCompletedSuccessfully)
            return true;
        if(!task.IsCompleted)
        {
            ImGui.TextUnformatted(waiting);
            return false;
        }
        ImGui.TextWrapped("The game's files couldn't be read.");
        if(ImGui.Button("Try again###places_retry"))
        {
            Brio.Log.Error(task.Exception!, "[Places] Reading failed.");
            again();
        }
        return false;
    }

    private void DrawSeasonList(List<PlaceCatalog.Season> seasons)
    {
        using var list = ImRaii.Child("###seasons_list");
        if(!list.Success)
            return;
        foreach(var season in seasons)
        {
            if(!season.Name.Contains(_placeSearch, StringComparison.OrdinalIgnoreCase) && !season.AlsoCalled.Contains(_placeSearch, StringComparison.OrdinalIgnoreCase))
                continue;
            if(ImGui.Selectable($"{season.Name}###season_{season.Name}", season.Name == _pickedSeason))
                _pickedSeason = season.Name;
            if(season.AlsoCalled.Length > 0)
                ImBrio.AttachToolTip($"Like {season.AlsoCalled}");
        }
    }

    private void DrawPlaceList(List<PlaceCatalog.Place> places)
    {
        if(ImGui.Selectable("Where I am now###place_here"))
        {
            var here = _places.FolderOfZone((uint)_clientState.TerritoryType);
            if(places.Find(p => p.Folder == here) is { } place)
                PickPlace(place);
            else
                Brio.NotifyInfo("This place isn't in the list.");
        }
        ImGui.Separator();

        using var list = ImRaii.Child("###places_list");
        if(!list.Success)
            return;

        if(_placeSearch.Trim() is { Length: > 0 } search)
        {
            foreach(var place in places)
                if(place.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || place.Region.Contains(search, StringComparison.OrdinalIgnoreCase))
                    DrawPlace(place);
            return;
        }

        // The big ones by region, in the order the game's story gets there. Duties and story maps at the end.
        if(!ReferenceEquals(_regionsOf, places))
        {
            _regionsOf = places;
            _regions = [.. places.Where(p => p.Big).GroupBy(p => p.Region.Length > 0 ? p.Region : "Elsewhere")
                .OrderBy(g => g.Key == "Elsewhere").ThenBy(g => g.Min(p => p.Expansion)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.Key, g.ToList()))];
            _regions.Add(("Duties and story places", places.Where(p => !p.Big).ToList()));
        }
        foreach(var (region, inside) in _regions)
        {
            if(!ImGui.CollapsingHeader($"{region} ({inside.Count})###region_{region}"))
                continue;
            ImGui.Indent(6 * ImGuiHelpers.GlobalScale);
            foreach(var place in inside)
                DrawPlace(place);
            ImGui.Unindent(6 * ImGuiHelpers.GlobalScale);
        }

        void DrawPlace(PlaceCatalog.Place place)
        {
            if(ImGui.Selectable($"{place.Name}###place_{place.Folder}", place.Folder == _pickedPlace))
                PickPlace(place);
            if(place.Region.Length > 0)
                ImBrio.AttachToolTip(place.Region);
        }
    }

    private object? _regionsOf;
    private List<(string Region, List<PlaceCatalog.Place> Places)> _regions = [];

    private void PickPlace(PlaceCatalog.Place place)
    {
        _pickedPlace = place.Folder;
        _piecesTask = Task.Run(() => _places.ReadPieces(place));
    }

    private unsafe void DrawPieces(List<PlaceCatalog.Piece> pieces)
    {
        ImBrio.Checkbox("Try one at a time###pieces_try", ref _tryOneByOne);
        ImBrio.AttachToolTip("On: the next thing you click takes the place of the last one, so you can look through the list quickly.\nOff: everything you click stays.");
        if(_tryOneByOne && _tried is { IsValid: true })
        {
            ImGui.SameLine();
            if(ImGui.Button("Keep this one###pieces_keep"))
                _tried = null;
            ImBrio.AttachToolTip("It stays, and the next thing you click is a new one.");
        }

        if(!ReferenceEquals(_piecesShownFor.From, pieces))
        {
            _pieceGroups = [.. pieces.GroupBy(p => p.Group).Select(g => (g.Key, g.Count()))]; // (already in order)
            if(_pieceGroups.FindIndex(g => g.Name == _pieceGroup) < 0)
                _pieceGroup = string.Empty; // none of those here
        }

        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f;
        ImGui.SetNextItemWidth(half);
        ImGui.InputTextWithHint("###pieces_search", "Search, like tree or lamp...", ref _pieceSearch, 128);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(half);
        using(var kinds = ImRaii.Combo("###pieces_kind", _pieceGroup.Length == 0 ? "All kinds" : _pieceGroup))
        {
            if(kinds.Success)
            {
                if(ImGui.Selectable($"All kinds ({pieces.Count:N0})###kind_all", _pieceGroup.Length == 0))
                    _pieceGroup = string.Empty;
                foreach(var (name, count) in _pieceGroups)
                    if(ImGui.Selectable($"{name} ({count:N0})###kind_{name}", name == _pieceGroup))
                        _pieceGroup = name;
            }
        }

        if(!ReferenceEquals(_piecesShownFor.From, pieces) || _piecesShownFor.Search != _pieceSearch || _piecesShownFor.Group != _pieceGroup || _piecesShownFor.Names != _worldCatalog.Version)
        {
            _piecesShownFor = (pieces, _pieceSearch, _pieceGroup, _worldCatalog.Version);
            // Every word has to fit somewhere: "gridania tree" finds the trees of Gridania.
            var words = _pieceSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var named = !_worldCatalog.HasNames ? pieces : pieces.Select(p => _worldCatalog.NameOf(p.Path) is { } better ? p with { Name = better } : p);
            _piecesShown = [.. named.Where(p => (_pieceGroup.Length == 0 || p.Group == _pieceGroup) && Array.TrueForAll(words, w =>
                p.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || p.Group.Contains(w, StringComparison.OrdinalIgnoreCase)
                || p.From.Contains(w, StringComparison.OrdinalIgnoreCase) || p.Path.Contains(w, StringComparison.OrdinalIgnoreCase)))];
            _pieceRows = BuildRows(_piecesShown, p => p.Group);
        }
        ImGui.TextDisabled($"{_piecesShown.Count:N0} of {pieces.Count:N0} things");
        ImGui.SameLine();
        ImBrio.Checkbox("Pictures###pieces_pictures", ref _showPictures);

        using var list = ImRaii.Child("###pieces_list");
        if(!list.Success)
            return;
        if(_piecesShown.Count == 0)
        {
            ImGui.TextWrapped("Nothing here.");
            return;
        }
        if(_showPictures)
        {
            DrawPieceGrid();
            return;
        }

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(_pieceRows.Count);
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                var row = _pieceRows[r];
                if(row.Header is not null)
                {
                    ImBrio.SeparatorText(row.Header);
                    continue;
                }

                var piece = _piecesShown[row.Index];
                string key = $"piece_{row.Index}";
                if(ImBrio.FavoriteStar(key, IsFav(piece.Kind, piece.Path)))
                    ToggleFav(piece.Kind, piece.Path, piece.Name, 0);
                ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);

                if(ImGui.Selectable($"{piece.Name}###{key}"))
                    SpawnPiece(piece);
                if(ImGui.IsItemHovered())
                    DrawPieceTip(piece);
                IconRightClick($"###rightclick_{key}", piece.Kind, piece.Path, piece.Name, 0, piece.Scale);
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private void DrawPieceTip(PlaceCatalog.Piece piece)
    {
        using var tip = ImRaii.Tooltip();
        var size = Vector3.Zero;
        if(_worldCatalog.Picture(piece.Path, out _, out size) is { } picture)
            ImGui.Image(picture.Handle, new Vector2(200 * ImGuiHelpers.GlobalScale));
        ImGui.TextUnformatted(piece.Name);
        if(size != Vector3.Zero)
        {
            size = Vector3.Abs(size * piece.Scale);
            ImGui.TextUnformatted($"About {MathF.Max(size.X, size.Z):0.#} m wide and {size.Y:0.#} m tall");
        }
        var from = piece.From.Length > 120 ? $"{piece.From[..120]}..." : piece.From;
        ImGui.TextDisabled($"Seen {piece.Count}x in {from}");
        ImGui.TextDisabled(piece.Path);
    }

    private unsafe void DrawPieceGrid()
    {
        float tile = 92 * ImGuiHelpers.GlobalScale, gap = ImGui.GetStyle().ItemSpacing.X, text = ImGui.GetTextLineHeight();
        int across = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + gap) / (tile + gap)));
        int rows = (_piecesShown.Count + across - 1) / across;

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(rows, tile + text + (ImGui.GetStyle().ItemSpacing.Y * 2));
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                for(int i = r * across; i < Math.Min((r + 1) * across, _piecesShown.Count); i++)
                {
                    if(i > r * across)
                        ImGui.SameLine();
                    var piece = _piecesShown[i];
                    using(ImRaii.Group())
                    {
                        var at = ImGui.GetCursorScreenPos();
                        if(ImGui.InvisibleButton($"###tile_{i}", new Vector2(tile)))
                            SpawnPiece(piece);
                        bool hovered = ImGui.IsItemHovered();
                        var draw = ImGui.GetWindowDrawList();
                        bool ready = true;
                        if(_worldCatalog.Picture(piece.Path, out ready, out _) is { } picture)
                        {
                            draw.AddImage(picture.Handle, at, at + new Vector2(tile));
                        }
                        else
                        {
                            draw.AddRectFilled(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.FrameBg));
                            draw.AddText(at + new Vector2(6 * ImGuiHelpers.GlobalScale), ImGui.GetColorU32(ImGuiCol.TextDisabled), !ready ? "..." : piece.Kind == ObjectPathKind.VFX ? "Effect" : "No picture");
                        }
                        if(hovered)
                        {
                            draw.AddRect(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.ButtonHovered), 0f, ImDrawFlags.None, 2f);
                            DrawPieceTip(piece);
                        }
                        IconRightClick($"###rightclick_tile_{i}", piece.Kind, piece.Path, piece.Name, 0, piece.Scale);
                        ImBrio.TruncatedText(piece.Name, tile);
                    }
                }
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    // ---------- Test build: catalog the world ----------

    private bool _catalogDuties;

    private void DrawWorldCatalog()
    {
        ImGui.TextWrapped("Goes through every object in the game and writes down what it is, what it looks like, how big it is, where it stands, and a name you can search for. The other tabs use the names right away. When it's done, the list can go into the plugin, so nobody else has to do this.");
        ImGui.Spacing();

        if(_worldCatalog.Running)
        {
            float part = _worldCatalog.Total == 0 ? 0f : _worldCatalog.Done / (float)_worldCatalog.Total;
            var left = _worldCatalog.SecondsLeft;
            ImGui.ProgressBar(part, new Vector2(-1, 0), _worldCatalog.Total == 0 ? "" : $"{_worldCatalog.Done:N0} of {_worldCatalog.Total:N0}");
            ImGui.TextUnformatted(_worldCatalog.Status);
            if(left > 0f)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(left < 90f ? "about a minute left" : $"about {left / 60f:0} minutes left");
            }
            if(ImGui.Button("Stop###catalog_stop"))
                _worldCatalog.Stop();
            ImGui.TextWrapped("You can close this window, play on or leave GPose meanwhile. The game may be a little less smooth until it's done.");
        }
        else
        {
            if(ImGui.Button(_worldCatalog.Count == 0 ? "Start###catalog_start" : "Go on###catalog_start", new Vector2(160 * ImGuiHelpers.GlobalScale, 0)))
                _worldCatalog.Start(_catalogDuties);
            ImBrio.AttachToolTip("Stopping and closing the game are fine: it goes on where it was. After a game update, press it again for what's new.");
            ImBrio.Checkbox("Duties and story places too (takes a lot longer)###catalog_duties", ref _catalogDuties);
            if(_worldCatalog.Status.Length > 0)
                ImGui.TextWrapped(_worldCatalog.Status);
        }

        int count = _worldCatalog.Count;
        if(count == 0)
            return;
        ImGui.Spacing();
        ImGui.TextDisabled($"{count:N0} things so far{(_worldCatalog.WithoutPicture > 0 ? $", {_worldCatalog.WithoutPicture:N0} without a picture (invisible things and effects, mostly)" : "")}.");
        if(ImGui.Button("Open the folder###catalog_folder"))
        {
            try
            {
                System.Diagnostics.Process.Start("explorer.exe", $"\"{_worldCatalog.Folder}\"");
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "Couldn't open the folder.");
            }
        }
        if(!_worldCatalog.Running)
        {
            ImGui.SameLine();
            if(ImBrio.HoldButton("catalog_over", "Start over", Dalamud.Interface.FontAwesomeIcon.Trash, 1.1f, new Vector2(120 * ImGuiHelpers.GlobalScale, 0), centerTest: true, tooltip: "[HOLD]\nThrows away the pictures and names it made"))
                _worldCatalog.StartOver();
        }
    }

    private async void SpawnPiece(PlaceCatalog.Piece piece)
    {
        if(_spawningPiece)
            return;
        _spawningPiece = true;
        try
        {
            var path = new ObjectPath(piece.Path);
            if(!path.IsValid)
            {
                if(path.PathKind != ObjectPathKind.NotAvailable) // (that one says so itself)
                    Brio.NotifyError("The game doesn't have that one anymore.");
                return;
            }

            var made = await _worldObjectService.SpawnPieceAsync(piece.Kind, piece.Path, piece.Name, piece.Scale, _tryOneByOne ? _tried : null, await global::Brio.Resources.Extra.PieceBounds.Read(piece.Path));
            if(made is null)
            {
                Brio.NotifyError($"{piece.Name} couldn't be spawned.");
                return;
            }
            _tried = _tryOneByOne ? made : null;
            _quickAccess.PushRecent(MakeEntry(piece.Kind, piece.Path, piece.Name, 0));
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Places] Couldn't spawn something.");
            Brio.NotifyError($"{piece.Name} couldn't be spawned.");
        }
        finally
        {
            _spawningPiece = false;
        }
    }
}
