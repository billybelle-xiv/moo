using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

/// <summary>
/// The coins for the particles. The gil coin comes from the icon in your own game files. More coins can be put in
/// BillyBrio's Coins folder (on your PC only, they aren't part of the plugin): two pictures each, named
/// "Name_front.png" and "Name_back.png". See-through parts give a coin its shape, so it doesn't have to be round.
/// </summary>
public class CoinPurse : IDisposable
{
    public const string GameCoin = "Gil (game icon)";
    private const int Size = 512, MaxCoins = 12;
    private const int Side = Size * Size * 4;

    private readonly IDataManager _data;
    private readonly ITextureProvider _textures;
    private readonly ITextureReadbackProvider _readback;

    private readonly Dictionary<string, byte[]> _ready = [];   // name -> its four layers
    private List<string>? _names;
    private bool _again;
    private Task<Dictionary<string, byte[]>>? _loading;
    private string _shown = "";          // which coins the texture holds
    private unsafe ID3D11Texture2D* _tex;

    public unsafe ID3D11ShaderResourceView* Srv { get; private set; }
    public int Count { get; private set; }
    public string Folder { get; }

    public CoinPurse(IDalamudPluginInterface pluginInterface, IDataManager data, ITextureProvider textures, ITextureReadbackProvider readback)
    {
        _data = data;
        _textures = textures;
        _readback = readback;
        Folder = Path.Combine(pluginInterface.ConfigDirectory.FullName, "Coins");
    }

    /// <summary>Every coin there is: your own ones, then the game's.</summary>
    public IReadOnlyList<string> Names
    {
        get
        {
            if(_names is null)
            {
                _names = [];
                try
                {
                    if(Directory.Exists(Folder))
                        _names.AddRange(Directory.GetFiles(Folder)
                            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp")
                            .Select(f => Path.GetFileNameWithoutExtension(f))
                            .Where(n => n.EndsWith("_front", StringComparison.OrdinalIgnoreCase))
                            .Select(n => n[..^6]).Order());
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "[Particles] Couldn't look in the Coins folder.");
                }
                _names.Add(GameCoin);
            }
            return _names;
        }
    }

    /// <summary>The ticked coins. Nothing chosen yet: your own coins if there are any, otherwise the game's.</summary>
    public List<string> Chosen(List<string>? picked)
    {
        if(picked is null)
            return Names.Count > 1 ? [.. Names.Where(n => n != GameCoin).Take(MaxCoins)] : [GameCoin];
        var list = Names.Where(picked.Contains).Take(MaxCoins).ToList();
        // A scene from someone else's PC can name coins you don't have.
        return list.Count == 0 && picked.Count > 0 ? [GameCoin] : list;
    }

    /// <summary>Looks in the folder again.</summary>
    public void Refresh()
    {
        _names = null;
        if(_loading is null)
            _ready.Clear();
        else
            _again = true; // it was still reading: what it brings is from before you pressed this
        _shown = "";
    }

    public unsafe bool EnsureReady(ID3D11Device* device, ID3D11DeviceContext* context, List<string>? picked, out string status)
    {
        var want = Chosen(picked);
        status = "";
        if(want.Count == 0)
        {
            Count = 0;
            status = "Tick at least one coin below.";
            return false;
        }
        var key = string.Join("|", want);
        if(key == _shown && Srv != null)
        {
            Count = want.Count;
            return true;
        }

        if(_loading is not null)
        {
            if(!_loading.IsCompleted)
            {
                status = "Getting the coins ready...";
                return Srv != null && Count > 0; // the old ones stay until the new ones are in
            }
            if(_loading.IsCompletedSuccessfully)
                foreach(var (name, layers) in _loading.Result)
                    _ready[name] = layers;
            _loading = null;
            if(_again)
                _ready.Clear();
            _again = false;
        }
        var missing = want.Where(n => !_ready.ContainsKey(n)).ToList();
        if(missing.Count > 0)
        {
            _loading = Task.Run(() => LoadAsync(missing));
            status = "Getting the coins ready...";
            return Srv != null && Count > 0;
        }

        // All there: put them in one texture.
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = Size, Height = Size, MipLevels = 0, ArraySize = (uint)want.Count * 4,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS,
        };
        ID3D11Texture2D* tex;
        if(device->CreateTexture2D(&desc, null, &tex).FAILED)
        {
            status = "Not enough video memory for the coins.";
            return false;
        }
        ID3D11ShaderResourceView* srv;
        if(device->CreateShaderResourceView((ID3D11Resource*)tex, null, &srv).FAILED)
        {
            tex->Release();
            status = "Couldn't create the coins.";
            return false;
        }
        const uint levels = 10; // 512 down to 1
        for(int n = 0; n < want.Count; n++)
            fixed(byte* p = _ready[want[n]])
                for(uint layer = 0; layer < 4; layer++)
                    context->UpdateSubresource((ID3D11Resource*)tex, (((uint)n * 4) + layer) * levels, null, p + (layer * Side), Size * 4, 0);
        context->GenerateMips(srv);
        Release();
        _tex = tex;
        Srv = srv;
        _shown = key;
        Count = want.Count;
        return true;
    }

    // ---------- Reading the pictures (in the background) ----------

    private async Task<Dictionary<string, byte[]>> LoadAsync(List<string> names)
    {
        var result = new Dictionary<string, byte[]>();
        foreach(var name in names)
        {
            var layers = new byte[Side * 4];
            try
            {
                if(name == GameCoin)
                {
                    var (pixels, w, h) = GameIcon();
                    var face = Fit(pixels, w, h, gold: true);
                    Paint(layers, face, face, grooves: true);
                }
                else
                {
                    var front = await ReadAsync(Find(name + "_front")!);
                    var back = Find(name + "_back") is { } b ? await ReadAsync(b) : front;
                    Paint(layers, front, back, grooves: false);
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, $"[Particles] Couldn't read the coin \"{name}\"; using a plain gold one.");
                var plain = new Vector4[Size * Size];
                for(int i = 0; i < plain.Length; i++)
                {
                    float u = (((i % Size) + 0.5f) / Size * 2f) - 1f, v = (((i / Size) + 0.5f) / Size * 2f) - 1f;
                    plain[i] = new Vector4(0.86f, 0.64f, 0.24f, Math.Clamp((0.985f - MathF.Sqrt((u * u) + (v * v))) * Size * 0.5f, 0f, 1f));
                }
                Paint(layers, plain, plain, grooves: true);
            }
            result[name] = layers;
        }
        return result;
    }

    private string? Find(string name)
        => new[] { ".png", ".jpg", ".jpeg", ".webp" }.Select(e => Path.Combine(Folder, name + e)).FirstOrDefault(File.Exists);

    private async Task<Vector4[]> ReadAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        using IDalamudTextureWrap wrap = await _textures.CreateFromImageAsync(bytes);
        var (spec, raw) = await _readback.GetRawImageAsync(wrap, new TextureModificationArgs { DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM }, leaveWrapOpen: true);
        int w = spec.Width, h = spec.Height, pitch = spec.Pitch > 0 ? spec.Pitch : w * 4;
        var pixels = new byte[w * h * 4];
        for(int y = 0; y < h; y++)
            Array.Copy(raw, y * pitch, pixels, y * w * 4, w * 4);
        return Fit(pixels, w, h, gold: false);
    }

    /// <summary>Gil's icon, straight from the game (icon mods aren't used).</summary>
    private (byte[] Pixels, int W, int H) GameIcon()
    {
        uint icon = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRow(1).Icon; // item 1 is gil
        var path = $"ui/icon/{icon / 1000 * 1000:D6}/{icon:D6}";
        var file = _data.GetFile<Lumina.Data.Files.TexFile>(path + "_hr1.tex") ?? _data.GetFile<Lumina.Data.Files.TexFile>(path + ".tex")
            ?? throw new FileNotFoundException(path);
        int w = file.Header.Width, h = file.Header.Height;
        if(w < 8 || h < 8 || file.ImageData.Length < w * h * 4)
            throw new InvalidDataException($"{path} is {w}x{h}");
        Brio.Log.Info($"[Particles] The gil coin uses the game's icon ({path}, {w}x{h}).");
        return (file.ImageData, w, h);
    }

    // Resizes a picture (blue, green, red, opacity) to our size, smoothly in both directions.
    // Icons: only the coin itself, and always a round one.
    private static Vector4[] Fit(byte[] src, int w, int h, bool gold)
    {
        float x0 = 0, y0 = 0, x1 = w, y1 = h;
        if(gold)
        {
            int l = w, t = h, r = -1, b = -1;
            for(int y = 0; y < h; y++)
                for(int x = 0; x < w; x++)
                    if(src[(((y * w) + x) * 4) + 3] > 128)
                    {
                        l = Math.Min(l, x);
                        r = Math.Max(r, x);
                        t = Math.Min(t, y);
                        b = Math.Max(b, y);
                    }
            if(r > l && b > t)
                (x0, y0, x1, y1) = (l, t, r + 1, b + 1);
        }
        else if(w != h) // keep its proportions
        {
            float half = Math.Max(w, h) * 0.5f;
            (x0, x1, y0, y1) = ((w * 0.5f) - half, (w * 0.5f) + half, (h * 0.5f) - half, (h * 0.5f) + half);
        }

        float stepX = (x1 - x0) / Size, stepY = (y1 - y0) / Size;
        float wideX = MathF.Max(1f, stepX), wideY = MathF.Max(1f, stepY);
        static float Weight(float d)
        {
            d = MathF.Abs(d);
            return d < 1f ? (((1.5f * d) - 2.5f) * d * d) + 1f : d < 2f ? ((((-0.5f * d) + 2.5f) * d - 4f) * d) + 2f : 0f;
        }

        Vector4 At(int x, int y)
        {
            if(!gold && (x < 0 || y < 0 || x >= w || y >= h))
                return Vector4.Zero;
            int i = ((Math.Clamp(y, 0, h - 1) * w) + Math.Clamp(x, 0, w - 1)) * 4;
            float a = src[i + 3] / 255f;
            return new Vector4(src[i + 2] / 255f * a, src[i + 1] / 255f * a, src[i] / 255f * a, a);
        }

        // Rows first, then columns.
        int top = (int)MathF.Floor(y0 - (2f * wideY)) - 1, bottom = (int)MathF.Ceiling(y1 + (2f * wideY)) + 1;
        var rows = new Vector4[(bottom - top) * Size];
        Parallel.For(top, bottom, y =>
        {
            for(int x = 0; x < Size; x++)
            {
                float at = x0 + ((x + 0.5f) * stepX) - 0.5f;
                var sum = Vector4.Zero;
                float total = 0f;
                for(int k = (int)MathF.Ceiling(at - (2f * wideX)); k <= at + (2f * wideX); k++)
                {
                    float weight = Weight((k - at) / wideX);
                    sum += At(k, y) * weight;
                    total += weight;
                }
                rows[((y - top) * Size) + x] = sum / total;
            }
        });
        var result = new Vector4[Size * Size];
        var plain = new Vector3(0.86f, 0.64f, 0.24f);
        Parallel.For(0, Size, y =>
        {
            float at = y0 + ((y + 0.5f) * stepY) - 0.5f;
            int first = Math.Max(top, (int)MathF.Ceiling(at - (2f * wideY))), last = Math.Min(bottom - 1, (int)MathF.Floor(at + (2f * wideY)));
            for(int x = 0; x < Size; x++)
            {
                var sum = Vector4.Zero;
                float total = 0f;
                for(int k = first; k <= last; k++)
                {
                    float weight = Weight((k - at) / wideY);
                    sum += rows[((k - top) * Size) + x] * weight;
                    total += weight;
                }
                sum /= total;
                float a = Math.Clamp(sum.W, 0f, 1f);
                var c = Vector3.Clamp(new Vector3(sum.X, sum.Y, sum.Z) / MathF.Max(sum.W, 0.02f), Vector3.Zero, Vector3.One);
                if(gold)
                {
                    float u = ((x + 0.5f) / Size * 2f) - 1f, v = ((y + 0.5f) / Size * 2f) - 1f;
                    c = Vector3.Lerp(plain, c, a);
                    a = Math.Clamp((0.985f - MathF.Sqrt((u * u) + (v * v))) * Size * 0.5f, 0f, 1f);
                }
                result[(y * Size) + x] = new Vector4(c, a);
            }
        });
        return result;
    }

    // ---------- Turning pictures into a coin ----------

    // How far the coin reaches in every direction (0 = right, going up and around).
    private static float[] Outline(Vector4[] face)
    {
        var reach = new float[Size];
        for(int i = 0; i < Size; i++)
        {
            float a = i / (float)Size * MathF.Tau, cos = MathF.Cos(a), sin = MathF.Sin(a);
            float r = 0.999f;
            for(; r > 0.05f; r -= 0.002f)
            {
                int x = (int)(((r * cos) + 1f) * 0.5f * Size), y = (int)((1f - (r * sin)) * 0.5f * Size);
                if(face[(Math.Clamp(y, 0, Size - 1) * Size) + Math.Clamp(x, 0, Size - 1)].W > 0.5f)
                    break;
            }
            reach[i] = r;
        }
        return reach;
    }

    private static void Paint(byte[] layers, Vector4[] front, Vector4[] back, bool grooves)
    {
        var outline = Outline(front);
        if(!ReferenceEquals(front, back))
        {
            // Both sides are one piece of metal: the back is stretched a tiny bit to the front's shape, seen from behind.
            var own = Outline(back);
            var fitted = new Vector4[back.Length];
            Parallel.For(0, Size, y =>
            {
                for(int x = 0; x < Size; x++)
                {
                    float u = ((x + 0.5f) / Size * 2f) - 1f, v = 1f - ((y + 0.5f) / Size * 2f);
                    float a = MathF.Atan2(v, u) / MathF.Tau;
                    float d = MathF.Sqrt((u * u) + (v * v));
                    float want = Around(outline, 0.5f - a), k = Around(own, a) / MathF.Max(want, 0.05f);
                    float sx = (((u * k) + 1f) * 0.5f * Size) - 0.5f, sy = ((1f - (v * k)) * 0.5f * Size) - 0.5f;
                    var c = Smooth(back, sx, sy);
                    fitted[(y * Size) + x] = c with { W = Math.Clamp((want - d) * Size * 0.5f, 0f, 1f) };
                }
            });
            back = fitted;
        }
        Side1(layers.AsSpan(0, Side * 2), front);
        Side1(layers.AsSpan(Side * 2, Side * 2), back);
        // The outline for the rim, and whether it has grooves, hide in the front relief's opacity.
        for(int i = 0; i < Size; i++)
        {
            layers[Side + (i * 4) + 3] = (byte)(outline[i] * 255f);
            layers[Side + (((Size + i) * 4) + 3)] = grooves ? (byte)255 : (byte)0;
        }
    }

    private static float Around(float[] outline, float turn)
    {
        float at = (turn - MathF.Floor(turn)) * Size;
        int i = (int)at;
        return float.Lerp(outline[i % Size], outline[(i + 1) % Size], at - i);
    }

    private static Vector4 Smooth(Vector4[] p, float x, float y)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        Vector4 At(int a, int b) => p[(Math.Clamp(b, 0, Size - 1) * Size) + Math.Clamp(a, 0, Size - 1)];
        return Vector4.Lerp(Vector4.Lerp(At(ix, iy), At(ix + 1, iy), x - ix), Vector4.Lerp(At(ix, iy + 1), At(ix + 1, iy + 1), x - ix), y - iy);
    }

    // One side: its color, then its relief (brighter parts stand out a little).
    private static void Side1(Span<byte> target, Vector4[] face)
    {
        var height = new float[Size * Size];
        // Color runs on past the edge, so soft edges have no dark outline.
        var middle = Vector3.Zero;
        float weight = 0f;
        foreach(var c in face)
        {
            middle += new Vector3(c.X, c.Y, c.Z) * c.W;
            weight += c.W;
        }
        middle /= MathF.Max(weight, 1f);
        for(int i = 0; i < face.Length; i++)
        {
            var c = Vector3.Lerp(middle, new Vector3(face[i].X, face[i].Y, face[i].Z), Math.Clamp(face[i].W * 4f, 0f, 1f));
            height[i] = Vector3.Dot(c, new Vector3(0.3f, 0.6f, 0.1f)) * 5f;
            target[i * 4] = (byte)(c.X * 255f);
            target[(i * 4) + 1] = (byte)(c.Y * 255f);
            target[(i * 4) + 2] = (byte)(c.Z * 255f);
            target[(i * 4) + 3] = (byte)(face[i].W * 255f);
        }
        var relief = target[Side..];
        const int reach = 3;
        for(int y = 0; y < Size; y++)
            for(int x = 0; x < Size; x++)
            {
                float gx = height[(y * Size) + Math.Min(x + reach, Size - 1)] - height[(y * Size) + Math.Max(x - reach, 0)];
                float gy = height[(Math.Min(y + reach, Size - 1) * Size) + x] - height[(Math.Max(y - reach, 0) * Size) + x];
                var n = Vector3.Normalize(new Vector3(-gx * 0.45f, gy * 0.45f, 1f));
                int at = ((y * Size) + x) * 4;
                relief[at] = (byte)(((n.X * 0.5f) + 0.5f) * 255f);
                relief[at + 1] = (byte)(((n.Y * 0.5f) + 0.5f) * 255f);
                relief[at + 2] = 255;
                relief[at + 3] = 128;
            }
    }

    private unsafe void Release()
    {
        if(Srv != null)
            Srv->Release();
        if(_tex != null)
            _tex->Release();
        Srv = null;
        _tex = null;
    }

    public void Dispose()
    {
        Release();
        Count = 0;
        GC.SuppressFinalize(this);
    }
}
