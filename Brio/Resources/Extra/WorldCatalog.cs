using Brio.Game.Core;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: goes through every object in the game and writes down what it is, what it looks like, how big it is, where it
/// stands and a name that makes sense. Only starts from the test build, can be stopped any time and goes on where it was.
/// The list comes with the plugin (names, sizes, places), so nobody else has to do that. The pictures are the game's own art, so those
/// don't come along: each one is drawn from your own game files the moment you see it.
/// </summary>
public sealed class WorldCatalog : IDisposable
{
    private const string ListName = "Brio.Resources.Embedded.Data.WorldCatalog.jsonl.gz";
    public const int Across = 8; // pictures per row and column of a sheet
    private const int PerSheet = Across * Across;
    private const int Side = Across * ModelPicture.Size;
    private const int Looks = 1; // goes up when more things can have a picture: those without one get another try
    private static readonly Guid s_jpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");

    public sealed class Entry
    {
        public string Path { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Group { get; set; } = "";
        public string Name { get; set; } = "";
        public string Season { get; set; } = "";
        public string Places { get; set; } = "";
        public int Count { get; set; }
        public float[] Scale { get; set; } = [];
        public float Width { get; set; }
        public float Height { get; set; }
        public float Depth { get; set; }
        public string Color { get; set; } = "";
        public int Sheet { get; set; } // 0: no picture
        public int Cell { get; set; }
        public int Looked { get; set; } // which way of looking it was, see Looks
    }

    private readonly PlaceCatalog _places;
    private readonly IDataManager _data;
    private readonly ModelReader _reader;
    private readonly ITextureProvider _textures;
    private readonly ITextureReadbackProvider _readback;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _shipped = new(StringComparer.Ordinal); // the list that comes with the plugin
    private Dictionary<string, string> _betterNames = new(StringComparer.Ordinal);
    private readonly Task _loading;
    private long _shownAt; // when the other tabs last got the new names
    private CancellationTokenSource? _stop;
    private readonly Stopwatch _time = new();
    private int _doneAtStart;
    private volatile bool _damaged;

    /// <summary>Only there in the test build and in one you built yourself.</summary>
    public bool Available { get; }

    public string Folder { get; }
    public bool Running { get; private set; }
    public string Status { get; private set; } = "";
    public int Done { get; private set; }
    public int Total { get; private set; }
    public int WithoutPicture { get; private set; }

    /// <summary>Goes up when there's something new to show.</summary>
    public int Version { get; private set; }

    public int Count { get { lock(_lock) return _known.Count; } }
    public bool HasNames { get { lock(_lock) return _known.Count + _shipped.Count > 0; } }

    public float SecondsLeft => Done - _doneAtStart < 64 ? 0f : (float)(_time.Elapsed.TotalSeconds / (Done - _doneAtStart) * (Total - Done));

    private string IndexFile => Path.Combine(Folder, "catalog.jsonl");
    private string NamesFile => Path.Combine(Folder, "names.json");
    public string SheetFile(int sheet) => Path.Combine(Folder, "Pictures", $"sheet_{sheet:0000}.jpg");

    public WorldCatalog(IDalamudPluginInterface plugin, IDataManager data, PlaceCatalog places, ITextureProvider textures, ITextureReadbackProvider readback)
    {
        _places = places;
        _data = data;
        _textures = textures;
        _readback = readback;
        _reader = new ModelReader(data);
        Available = plugin.IsDev || plugin.IsTesting;
        Folder = Path.Combine(plugin.ConfigDirectory.FullName, "World catalog");
        _loading = Task.Run(Load);
    }

    private void Load()
    {
        // Read first, and only then hold the lock: a window that asks for a name would wait for all of it.
        List<Entry> read = [];
        try
        {
            {
                using(var packed = typeof(WorldCatalog).Assembly.GetManifestResourceStream(ListName))
                {
                    if(packed is not null) // (not there until the first list is made)
                    {
                        using var lines = new StreamReader(new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionMode.Decompress));
                        while(lines.ReadLine() is { } line)
                            if(JsonSerializer.Deserialize<Entry>(line) is { Path.Length: > 0 } entry)
                                read.Add(entry);
                    }
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[World catalog] Couldn't read the list that comes with the plugin.");
        }
        lock(_lock)
            foreach(var entry in read)
                _shipped[entry.Path] = entry;
        read.Clear();

        try
        {
            Dictionary<string, string>? names = null;
            {
                if(File.Exists(IndexFile))
                {
                    foreach(var line in File.ReadLines(IndexFile))
                    {
                        try
                        {
                            if(JsonSerializer.Deserialize<Entry>(line) is { Path.Length: > 0 } entry)
                                read.Add(entry);
                        }
                        catch(JsonException) { _damaged = true; } // half a line, from when the game closed: that one is done again
                    }
                }
                if(File.Exists(NamesFile))
                    names = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(NamesFile));
            }
            lock(_lock)
            {
                foreach(var entry in read)
                    _known[entry.Path] = entry;
                _betterNames = names ?? _betterNames;
            }
            Version++;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[World catalog] Couldn't read what's there already.");
        }
    }

    public Entry? Find(string path)
    {
        lock(_lock)
            return _known.GetValueOrDefault(path) ?? _shipped.GetValueOrDefault(path);
    }

    /// <summary>How far a model reaches in every direction, from its own middle. Reads files: not for the game's own thread.</summary>
    public (Vector3 Min, Vector3 Max)? BoundsOf(string path)
    {
        try
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach(var part in _reader.Read(path))
                foreach(var i in part.Triangles)
                    if(float.IsFinite(part.Points[i].LengthSquared()))
                        (min, max) = (Vector3.Min(min, part.Points[i]), Vector3.Max(max, part.Points[i]));
            return max.X >= min.X ? (min, max) : null;
        }
        catch(Exception ex)
        {
            Brio.Log.Verbose(ex, $"[World catalog] Couldn't measure {path}.");
            return null;
        }
    }

    /// <summary>The best name there is, or null.</summary>
    public string? NameOf(string path)
    {
        lock(_lock)
            return _betterNames.TryGetValue(path, out var better) ? better
                : _shipped.TryGetValue(path, out var known) && known.Name.Length > 0 && !(known.Width == 0f && _known.TryGetValue(path, out var own) && own.Sheet > 0) ? known.Name
                : _known.TryGetValue(path, out var entry) && entry.Name.Length > 0 ? entry.Name : null; // (yours knows more when it has a picture and the other one doesn't)
    }

    /// <summary>The whole world from the list that comes with the plugin, without looking around first. Null when there is none.</summary>
    public PlaceCatalog.World? ShippedWorld()
    {
        _loading.Wait(); // (called in the background) it may still be reading the list
        List<Entry> all;
        lock(_lock)
            all = [.. _shipped.Values];
        if(all.Count == 0)
            return null;

        var pieces = all.ConvertAll(e => (e.Season, Piece: new PlaceCatalog.Piece(
            e.Kind switch { "Effect" => ObjectPathKind.VFX, "Group" => ObjectPathKind.SharedGroup, _ => ObjectPathKind.Model },
            e.Path, e.Name, e.Group, e.Scale is [var x, var y, var z] ? new Vector3(x, y, z) : Vector3.One, e.Count, e.Places)));
        return PlaceCatalog.WorldOf(pieces);
    }

    public void Start(bool everything)
    {
        if(Running || !Available)
            return;
        Running = true;
        Done = Total = WithoutPicture = 0;
        Status = "Getting ready...";
        _stop?.Dispose();
        var stop = (_stop = new CancellationTokenSource()).Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await _loading; // or things you already have would be done again
                await Run(everything, stop);
                Status = "All done!";
            }
            catch(OperationCanceledException)
            {
                Status = "Stopped. It goes on from here whenever you like.";
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "[World catalog] Stopped by an error.");
                Status = $"Something went wrong: {ex.Message}";
            }
            finally
            {
                _time.Stop();
                Running = false;
                Version++;
            }
        });
    }

    public void Stop()
    {
        Status = "Stopping...";
        _stop?.Cancel();
    }

    /// <summary>Throws away what it wrote (your names.json stays).</summary>
    public void StartOver()
    {
        if(Running)
            return;
        try
        {
            lock(_lock)
                _known.Clear();
            if(File.Exists(IndexFile))
                File.Delete(IndexFile);
            var pictures = Path.Combine(Folder, "Pictures");
            if(Directory.Exists(pictures))
                foreach(var file in Directory.GetFiles(pictures, "sheet_*.jpg"))
                    File.Delete(file);
            Status = "";
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[World catalog] Couldn't delete everything.");
            Status = "Some files couldn't be deleted. Try again in a moment.";
        }
        Version++;
    }

    private async Task Run(bool everything, CancellationToken stop)
    {
        Directory.CreateDirectory(Path.Combine(Folder, "Pictures"));

        Status = "Looking around the world...";
        var places = _places.ReadPlaces();
        if(everything)
            places = [.. places.Select(p => p with { Big = true })];
        var world = _places.ReadWorld(places, p => Status = $"Looking around the world... {p * 100f:0}%", stop);

        var seasonOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach(var season in world.Seasons)
            foreach(var piece in season.Pieces)
                seasonOf.TryAdd(piece.Path, season.Name);

        // Holidays first, then what has a real name, then everything else.
        var todo = new List<PlaceCatalog.Piece>();
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // names given so far
        int sheet = 0;
        bool older = _damaged; // half a line at the end would spoil the next one
        _damaged = false;
        lock(_lock)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var again = _known.Values.Where(e => e.Sheet == 0 && e.Kind != "Effect" && e.Looked < Looks).ToDictionary(e => e.Path, StringComparer.Ordinal);
            foreach(var piece in world.Everything.OrderBy(p => seasonOf.ContainsKey(p.Path) ? 0 : p.Group == PlaceCatalog.Named ? 1 : 2))
            {
                if(!seen.Add(piece.Path))
                    continue;
                Total++;
                if(!again.ContainsKey(piece.Path) && _known.TryGetValue(piece.Path, out var had))
                {
                    Done++;
                    if(had.Scale.Length != 3) // from before this was written down
                    {
                        had.Scale = [piece.Scale.X, piece.Scale.Y, piece.Scale.Z];
                        older = true;
                    }
                }
                else
                    todo.Add(piece);
            }
            // Also from places that aren't looked at this time.
            foreach(var entry in again.Values)
            {
                if(!seen.Add(entry.Path))
                    continue;
                Total++;
                if(entry.Season.Length > 0)
                    seasonOf.TryAdd(entry.Path, entry.Season);
                todo.Add(new PlaceCatalog.Piece(entry.Kind == "Group" ? ObjectPathKind.SharedGroup : ObjectPathKind.Model, entry.Path, entry.Name, entry.Group,
                    entry.Scale is [var x, var y, var z] ? new Vector3(x, y, z) : Vector3.One, entry.Count, entry.Places));
            }
            foreach(var entry in _known.Values.Where(e => !again.ContainsKey(e.Path)))
            {
                sheet = Math.Max(sheet, entry.Sheet);
                CountName(used, entry.Name);
            }
            WithoutPicture = _known.Values.Count(e => e.Sheet == 0 && !again.ContainsKey(e.Path));
            if(older)
            {
                File.WriteAllLines(IndexFile + ".new", _known.Values.Select(e => JsonSerializer.Serialize(e)));
                File.Move(IndexFile + ".new", IndexFile, true);
            }
        }
        _doneAtStart = Done;
        _time.Restart();
        Status = "Taking pictures...";

        var waiting = new List<(Entry Entry, byte[] Picture)>();
        int threads = Math.Clamp(Environment.ProcessorCount / 3, 1, 4); // the game wants some too
        foreach(var batch in todo.Chunk(PerSheet))
        {
            stop.ThrowIfCancellationRequested();
            var results = new (Entry Entry, byte[]? Picture)[batch.Length];
            Parallel.For(0, batch.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i => results[i] = Look(batch[i], seasonOf.GetValueOrDefault(batch[i].Path, "")));

            var plain = new List<Entry>();
            foreach(var (entry, picture) in results) // in order, so the numbers behind the names make sense
            {
                if(batch.First(p => p.Path == entry.Path).Group != PlaceCatalog.Named)
                    entry.Name = ThingNames.Numbered(used, entry.Name);
                if(picture is null)
                    plain.Add(entry);
                else
                    waiting.Add((entry, picture));
            }
            Write(plain);
            while(waiting.Count >= PerSheet)
            {
                await WriteSheet(++sheet, waiting.GetRange(0, PerSheet));
                waiting.RemoveRange(0, PerSheet);
            }
            await Task.Delay(15, stop);
        }
        if(waiting.Count > 0)
            await WriteSheet(++sheet, waiting);
    }

    private (Entry, byte[]?) Look(PlaceCatalog.Piece piece, string season)
    {
        var entry = new Entry
        {
            Path = piece.Path,
            Kind = piece.Kind switch { ObjectPathKind.VFX => "Effect", ObjectPathKind.SharedGroup => "Group", _ => "Model" },
            Group = piece.Group,
            Season = season,
            Places = piece.From,
            Count = piece.Count,
            Scale = [piece.Scale.X, piece.Scale.Y, piece.Scale.Z],
            Looked = Looks,
        };

        ModelPicture.Result? picture = null;
        if(piece.Kind != ObjectPathKind.VFX)
        {
            try
            {
                picture = ModelPicture.Draw(_reader.Read(piece.Path));
            }
            catch(Exception ex)
            {
                Brio.Log.Verbose(ex, $"[World catalog] No picture of {piece.Path}.");
            }
        }

        var size = Vector3.Zero;
        if(picture is not null)
        {
            size = Vector3.Abs((picture.Max - picture.Min) * piece.Scale);
            (entry.Width, entry.Height, entry.Depth) = (size.X, size.Y, size.Z);
            entry.Color = ModelPicture.ColorName(picture.Color);
        }
        entry.Name = piece.Group == PlaceCatalog.Named ? piece.Name : ThingNames.NameFor(entry.Path, entry.Kind, entry.Group, entry.Color, entry.Season, entry.Places, size);
        return (entry, picture?.Rgba);
    }

    private static void CountName(Dictionary<string, int> used, string name)
    {
        int hash = name.LastIndexOf(" #", StringComparison.Ordinal);
        int n = 1;
        if(hash > 0 && int.TryParse(name[(hash + 2)..], out var had))
            (name, n) = (name[..hash], had);
        used[name] = Math.Max(used.GetValueOrDefault(name), n);
    }

    private async Task WriteSheet(int sheet, List<(Entry Entry, byte[] Picture)> things)
    {
        var all = new byte[Side * Side * 4];
        for(int i = 0; i < things.Count; i++)
        {
            var (entry, picture) = things[i];
            (entry.Sheet, entry.Cell) = (sheet, i);
            int left = i % Across * ModelPicture.Size, top = i / Across * ModelPicture.Size;
            for(int y = 0; y < ModelPicture.Size; y++)
                Buffer.BlockCopy(picture, y * ModelPicture.Size * 4, all, (((top + y) * Side) + left) * 4, ModelPicture.Size * 4);
        }

        // The picture first: if something stops us here, these are simply done again.
        using(var texture = await _textures.CreateFromRawAsync(RawImageSpecification.Rgba32(Side, Side), all.AsMemory(), "BillyBrio world catalog"))
            await _readback.SaveToFileAsync(texture, s_jpeg, SheetFile(sheet), leaveWrapOpen: true);
        Write([.. things.Select(t => t.Entry)]);
    }

    private void Write(List<Entry> entries)
    {
        if(entries.Count == 0)
            return;
        lock(_lock)
        {
            File.AppendAllLines(IndexFile, entries.Select(e => JsonSerializer.Serialize(e)));
            foreach(var entry in entries)
                _known[entry.Path] = entry;
        }
        Done += entries.Count;
        WithoutPicture += entries.Count(e => e.Sheet == 0);
        // The other tabs sort everything again for this, so not after every few things.
        if(Environment.TickCount64 - _shownAt > 20_000)
        {
            _shownAt = Environment.TickCount64;
            Version++;
        }
    }

    // ---------- Pictures the moment you see them ----------

    private sealed class Shown
    {
        public IDalamudTextureWrap? Texture;
        public Vector3 Size;
        public bool Ready;
        public long LastSeen;
    }

    private readonly Dictionary<string, Shown> _shown = new(StringComparer.Ordinal);
    private readonly List<string> _wanted = []; // the last ones first: that's where you are in the list now
    private int _painters;
    private bool _disposed;

    /// <summary>A picture drawn right now from your own game files. Null while it isn't there yet (or never will be, when ready).</summary>
    public IDalamudTextureWrap? Picture(string path, out bool ready, out Vector3 size)
    {
        long now = Environment.TickCount64;
        lock(_shown)
        {
            if(_shown.TryGetValue(path, out var had))
            {
                had.LastSeen = now;
                (ready, size) = (had.Ready, had.Size);
                return had.Texture;
            }

            // Room for new ones: what you haven't looked at for a while goes.
            if(_shown.Count > 500)
            {
                foreach(var (old, gone) in _shown.Where(s => now - s.Value.LastSeen > 5000).ToArray())
                {
                    if(!gone.Ready)
                        _wanted.Remove(old);
                    gone.Texture?.Dispose();
                    _shown.Remove(old);
                }
            }

            _shown[path] = new Shown { LastSeen = now };
            _wanted.Add(path);
            if(_painters < 2 && !_disposed)
            {
                _painters++;
                _ = Task.Run(Paint);
            }
        }
        (ready, size) = (false, default);
        return null;
    }

    private async Task Paint()
    {
        while(true)
        {
            string path;
            lock(_shown)
            {
                if(_disposed || _wanted.Count == 0)
                {
                    _painters--;
                    return;
                }
                path = _wanted[^1];
                _wanted.RemoveAt(_wanted.Count - 1);
            }

            IDalamudTextureWrap? texture = null;
            var size = Vector3.Zero;
            try
            {
                if(path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                {
                    if(EffectPicture.Draw(_data, path) is { } effect)
                        texture = await _textures.CreateFromRawAsync(RawImageSpecification.Rgba32(ModelPicture.Size, ModelPicture.Size), effect.AsMemory(), "BillyBrio effect picture");
                }
                else if(ModelPicture.Draw(_reader.Read(path)) is { } picture)
                {
                    size = picture.Max - picture.Min;
                    texture = await _textures.CreateFromRawAsync(RawImageSpecification.Rgba32(ModelPicture.Size, ModelPicture.Size), picture.Rgba.AsMemory(), "BillyBrio object picture");
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Verbose(ex, $"[World catalog] No picture of {path}.");
            }

            lock(_shown)
            {
                if(!_disposed && _shown.TryGetValue(path, out var spot) && !spot.Ready)
                    (spot.Texture, spot.Size, spot.Ready) = (texture, size, true);
                else
                    texture?.Dispose(); // you scrolled on
            }
        }
    }

    public void Dispose()
    {
        _stop?.Cancel();
        lock(_shown)
        {
            _disposed = true;
            _wanted.Clear();
            foreach(var shown in _shown.Values)
                shown.Texture?.Dispose();
            _shown.Clear();
        }
    }
}
