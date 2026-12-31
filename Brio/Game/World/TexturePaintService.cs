using Brio.UI.Controls.Stateless;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.GPose;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: paint on a character's textures in GPose (e.g. a red waterline under a pulled-down
/// eyelid). The texture is shown flat in a window; you paint there and the character updates live.
/// Paint lives in the texture, so it follows posing and gets lit like the rest of the skin.
/// It only lasts while you're in GPose: leaving GPose puts every original texture back.
/// (Everything using the exact same texture file shows the paint too, e.g. copies of the same character.)
/// </summary>
public unsafe class TexturePaintService : IDisposable
{
    private const uint DiffuseSamplerId = 0x115306BE; // g_SamplerDiffuse
    private static readonly Guid IidSrv1 = new("91308b87-9040-411d-8c67-c39253ce3802"); // ID3D11ShaderResourceView1

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly GPoseService _gPoseService;
    private readonly EntityManager _entityManager;
    private readonly ITextureReadbackProvider _readback;
    private readonly ITextureProvider _textures;

    // Color dropper (pick a color anywhere on the screen)
    private bool _pickingScreen;
    private Task<Vector3?>? _screenPick;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;

    private readonly Dictionary<string, Session> _sessions = [];

    // Window state
    private bool _open;
    private IGameObject? _actor;
    private string _actorName = "";
    private ActorEntity? _entity; // who _actor is in the list: once they're gone, so is their model
    private string? _pickedFile;
    private Vector3 _color = new(0.55f, 0.16f, 0.16f);
    private float _size = 24f;
    private float _softness = 0.6f;
    private float _strength = 0.5f;
    private bool _erase;
    private bool _showMarker = true;
    private float _zoom = -1f;
    private Vector2 _pan;
    private string _message = "";
    private bool _hasHuman;
    private DateTime _lastReattach = DateTime.MinValue;

    public static TexturePaintService? Instance { get; private set; }

    public TexturePaintService(IDalamudPluginInterface pluginInterface, GPoseService gPoseService, EntityManager entityManager, ITextureReadbackProvider readback, ITextureProvider textures)
    {
        _textures = textures;
        Instance = this;
        _pluginInterface = pluginInterface;
        _gPoseService = gPoseService;
        _entityManager = entityManager;
        _readback = readback;
        _pluginInterface.UiBuilder.Draw += OnDraw;
        _pluginInterface.UiBuilder.HideUi += OnHideUi;
    }

    /// <summary>Opens the paint window for the selected actor.</summary>
    public void Open(global::Brio.Entities.Core.Entity? entity = null)
    {
        if(!_gPoseService.IsGPosing)
            return;
        if(entity is ActorEntity actor)
        {
            _entity = actor;
            _actor = actor.GameObject;
            _actorName = actor.FriendlyName;
            _pickedFile = null;
        }
        else
        {
            UseSelectedActor();
        }
        _message = "";
        _open = true;
    }

    private void UseSelectedActor()
    {
        if(_entityManager.SelectedEntity is ActorEntity actor)
        {
            _entity = actor;
            _actor = actor.GameObject;
            _actorName = actor.FriendlyName;
            _pickedFile = null;
        }
    }

    // ---------- Sessions ----------

    private sealed class Session
    {
        public string FileName = "";
        public string Label = "";
        public bool IsDecal; // face paint layer: paint sets see-through too
        public int W, H;
        public byte[] Original = [];
        public byte[] Painted = [];
        public byte[] StrokeBase = [];
        public float[] StrokeMask = [];
        public Task<(RawImageSpecification Specification, byte[] RawData)>? Loading;
        public string? Error;
        public bool Ready;

        public ID3D11Texture2D* Tex;
        public ID3D11ShaderResourceView* Srv;
        public ID3D11ShaderResourceView* Srv1;

        // Where it's swapped in.
        public TextureResourceHandle* Handle;
        public KernelTexture* Kernel;
        public void* OrigSrv;
        public bool Attached;

        public Rect Dirty = Rect.Empty;
        public Rect Marker = Rect.Empty;
        public Vector2 MarkerAt = new(-1, -1);
        public float MarkerSize;
        public string? SavedAs; // saving again writes over your own file, nobody else's

        public bool Stroking;
        public Rect StrokeRect = Rect.Empty;
        public Vector2 LastStamp;
        public readonly List<UndoStep> Undo = [];
        public readonly List<UndoStep> Redo = [];
    }

    private readonly record struct UndoStep(Rect Area, byte[] Pixels);

    private struct Rect
    {
        public int X0, Y0, X1, Y1; // X1/Y1 exclusive
        public static Rect Empty => new() { X0 = int.MaxValue, Y0 = int.MaxValue, X1 = int.MinValue, Y1 = int.MinValue };
        public readonly bool IsEmpty => X1 <= X0 || Y1 <= Y0;
        public readonly int W => X1 - X0;
        public readonly int H => Y1 - Y0;
        public void Add(Rect r)
        {
            if(r.IsEmpty) return;
            X0 = Math.Min(X0, r.X0); Y0 = Math.Min(Y0, r.Y0);
            X1 = Math.Max(X1, r.X1); Y1 = Math.Max(Y1, r.Y1);
        }
        public static Rect Around(Vector2 c, float r, int w, int h)
            => new()
            {
                X0 = Math.Clamp((int)MathF.Floor(c.X - r) - 1, 0, w),
                Y0 = Math.Clamp((int)MathF.Floor(c.Y - r) - 1, 0, h),
                X1 = Math.Clamp((int)MathF.Ceiling(c.X + r) + 2, 0, w),
                Y1 = Math.Clamp((int)MathF.Ceiling(c.Y + r) + 2, 0, h),
            };
    }

    /// <summary>Wraps the game's own texture view so Dalamud can read it back (it isn't ours: never released here).</summary>
    private sealed class GameTextureWrap(nint srv, int width, int height) : IDalamudTextureWrap
    {
        public ImTextureID Handle => new(srv);
        public int Width => width;
        public int Height => height;
        public void Dispose() { }
    }

    private bool EnsureDevice()
    {
        if(_device != null)
            return true;
        var handle = _pluginInterface.UiBuilder.DeviceHandle;
        if(handle == 0)
            return false;
        _device = (ID3D11Device*)handle;
        _device->AddRef();
        ID3D11DeviceContext* context;
        _device->GetImmediateContext(&context);
        _context = context;
        return true;
    }

    private record struct TexEntry(string FileName, string Label, uint SamplerId, nint Handle, bool Modded, int Pixels, bool IsFace, bool IsSkinColor, bool IsDecal = false);

    private static string Short(string path)
    {
        var p = path;
        if(p.StartsWith('|'))
        {
            int bar = p.IndexOf('|', 1);
            if(bar > 0) p = p[(bar + 1)..];
        }
        int slash = Math.Max(p.LastIndexOf('/'), p.LastIndexOf('\\'));
        return slash >= 0 ? p[(slash + 1)..] : p;
    }

    private static readonly string[] SlotNames = ["Head", "Body", "Hands", "Legs", "Feet", "Earrings", "Necklace", "Bracelets", "Right ring", "Left ring", "Hair", "Face", "Ears/tail", "Tail", "Extra"];

    /// <summary>Penumbra gives modded files a "|...|" prefix or a path on disk; vanilla ones are plain game paths.</summary>
    private static bool IsModded(string file)
        => file.StartsWith('|') || file.Contains(":\\") || file.Contains(":/");

    private static bool LooksLikeColorName(string file)
    {
        var n = Short(file).ToLowerInvariant();
        return n.Contains("_base") || n.EndsWith("_d.tex", StringComparison.Ordinal) || n.Contains("_diff") || n.Contains("_col");
    }

    private const uint NormalSamplerId = 0x0C5EC1F1; // g_SamplerNormal
    private const uint MaskSamplerId = 0x8A4E82B6;   // g_SamplerMask
    private const uint SpecularSamplerId = 0x2B99E025; // g_SamplerSpecular

    /// <summary>Normal maps, masks, specular, index and similar: not something to paint color on.</summary>
    private static bool IsDataTexture(TexEntry e)
    {
        if(e.SamplerId is NormalSamplerId or MaskSamplerId or SpecularSamplerId)
            return true;
        var n = Path.GetFileNameWithoutExtension(Short(e.FileName)).ToLowerInvariant();
        string[] tags = ["_n", "_norm", "_normal", "_m", "_mask", "_s", "_spec", "_specular", "_id", "_index", "_mult", "_catchlight", "_env", "_tile", "_wave", "_flow", "_sphere"];
        foreach(var tag in tags)
            if(n.EndsWith(tag, StringComparison.Ordinal) || n.Contains(tag + "_", StringComparison.Ordinal))
                return true;
        return n.Contains("normal") || n.Contains("mask") || n.Contains("catchlight") || n.Contains("dummy");
    }

    private static bool LooksLikeColor(TexEntry e)
    {
        if(e.IsDecal)
            return true;
        if(IsDataTexture(e) && !e.IsSkinColor)
            return false;
        if(e.IsSkinColor || (e.Modded && e.IsFace))
            return true; // a sculpt's own skin texture can be named anything
        return e.SamplerId == DiffuseSamplerId || LooksLikeColorName(e.FileName);
    }

    private List<TexEntry> ListTextures()
    {
        var list = new List<TexEntry>();
        try
        {
            if(_entity is { IsAttached: false })
            {
                _entity = null;
                _actor = null;
                _actorName = "";
                _pickedFile = null;
            }
            if(_actor is not ICharacter chara || _actor.Address == 0)
                return list;
            var bcb = chara.GetCharacterBase();
            if(bcb == null)
                return list;
            var cb = &bcb->CharacterBase;
            if(((SceneObject*)cb)->GetObjectType() != ObjectType.CharacterBase)
                return list;

            var seen = new HashSet<string>();
            for(int slot = 0; slot < cb->SlotCount; slot++)
            {
                var model = cb->Models[slot];
                if(model == null)
                    continue;
                for(int m = 0; m < model->MaterialCount; m++)
                {
                    var mat = model->Materials[m];
                    if(mat == null || mat->Textures == null)
                        continue;
                    string matName = mat->MaterialResourceHandle != null ? Short(((ResourceHandle*)mat->MaterialResourceHandle)->FileName.ToString()) : "?";
                    string shader = "";
                    var mrh = mat->MaterialResourceHandle;
                    if(mrh != null && mrh->Strings != null)
                        shader = global::System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)(mrh->Strings + mrh->ShpkNameOffset)) ?? "";
                    bool skin = shader.StartsWith("skin", StringComparison.OrdinalIgnoreCase);
                    for(int t = 0; t < mat->TextureCount; t++)
                    {
                        var entry = mat->Textures[t];
                        if(entry.Texture == null || entry.Texture->Texture == null)
                            continue;
                        var file = ((ResourceHandle*)entry.Texture)->FileName.ToString();
                        if(string.IsNullOrEmpty(file) || !seen.Add(file))
                            continue;
                        string slotName = slot < SlotNames.Length ? SlotNames[slot] : $"Slot {slot}";
                        var k = entry.Texture->Texture;
                        bool modded = IsModded(file);
                        list.Add(new TexEntry(file,
                            $"{slotName} · {Short(file)} · {k->ActualWidth}x{k->ActualHeight}{(modded ? " · modded" : " · vanilla")}  ({matName})",
                            entry.Id, (nint)entry.Texture, modded, (int)(k->ActualWidth * k->ActualHeight), slotName == "Face",
                            skin && (entry.Id == DiffuseSamplerId || LooksLikeColorName(file))));
                    }
                }
            }

            // The face paint layer: unlike the face texture it isn't mirrored, so one side can be painted alone.
            _hasHuman = cb->GetModelType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType.Human;
            if(_hasHuman)
            {
                var decal = ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)cb)->Decal;
                if(decal != null && decal->Texture != null)
                {
                    var file = ((ResourceHandle*)decal)->FileName.ToString();
                    if(!string.IsNullOrEmpty(file) && seen.Add(file))
                    {
                        var k = decal->Texture;
                        list.Insert(0, new TexEntry(file,
                            $"Face paint layer (not mirrored: one side at a time) · {Short(file)} · {k->ActualWidth}x{k->ActualHeight}",
                            0, (nint)decal, IsModded(file), (int)(k->ActualWidth * k->ActualHeight), true, false, true));
                    }
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Paint] Couldn't list the textures.");
        }
        return list;
    }

    private void StartSession(TexEntry entry)
    {
        var handle = (TextureResourceHandle*)entry.Handle;
        var kernel = handle->Texture;
        if(kernel == null || kernel->D3D11ShaderResourceView == null)
        {
            _message = "That texture isn't loaded yet.";
            return;
        }

        var session = new Session { FileName = entry.FileName, Label = entry.Label, IsDecal = entry.IsDecal };
        // Hold the texture so it can't go away while it's read.
        ((ResourceHandle*)handle)->IncRef();
        session.Handle = handle;
        session.Kernel = kernel;
        var wrap = new GameTextureWrap((nint)kernel->D3D11ShaderResourceView, (int)kernel->ActualWidth, (int)kernel->ActualHeight);
        session.Loading = _readback.GetRawImageAsync(wrap, new TextureModificationArgs { DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM }, leaveWrapOpen: true);
        _sessions[entry.FileName] = session;
        _message = "";
        _zoom = -1f;
        Brio.Log.Info($"[Paint] Reading {entry.FileName} ({kernel->ActualWidth}x{kernel->ActualHeight}, {kernel->TextureFormat}).");
    }

    private void FinishLoading(Session s)
    {
        if(s.Loading is null || !s.Loading.IsCompleted)
            return;
        var task = s.Loading;
        s.Loading = null;
        var handle = s.Handle;

        try
        {
            if(!task.IsCompletedSuccessfully)
                throw task.Exception?.InnerException ?? new Exception("reading the texture failed");

            var (spec, raw) = task.Result;
            int w = spec.Width, h = spec.Height;
            int pitch = spec.Pitch > 0 ? spec.Pitch : w * 4;
            var pixels = new byte[w * h * 4];
            for(int y = 0; y < h; y++)
                Buffer.BlockCopy(raw, y * pitch, pixels, y * w * 4, w * 4);

            s.W = w; s.H = h;
            s.Original = pixels;
            s.Painted = (byte[])pixels.Clone();
            s.StrokeBase = new byte[pixels.Length];
            s.StrokeMask = new float[w * h];

            if(!EnsureDevice() || !CreateOwnTexture(s))
                throw new Exception("couldn't make the paint texture");

            // Attach takes its own hold. Only then let go of the one for reading: if the character was
            // redrawn meanwhile that's the last one, and the texture would be gone before we use it.
            s.Handle = null; s.Kernel = null;
            bool attached = Attach(s, handle);
            ((ResourceHandle*)handle)->DecRef();
            if(!attached)
                s.Error = "The texture changed while it was being read; try again.";
            s.Ready = s.Error is null;
            Brio.Log.Info($"[Paint] Painting on {s.FileName} ({w}x{h}).");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[Paint] Couldn't read {s.FileName}.");
            s.Error = $"Couldn't read this texture: {ex.Message}";
            if(s.Handle != null)
            {
                ((ResourceHandle*)s.Handle)->DecRef();
                s.Handle = null; s.Kernel = null;
            }
        }
    }

    private bool CreateOwnTexture(Session s)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)s.W,
            Height = (uint)s.H,
            MipLevels = 0, // full mip chain
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS,
        };
        ID3D11Texture2D* tex;
        if(_device->CreateTexture2D(&desc, null, &tex).FAILED)
            return false;
        ID3D11ShaderResourceView* srv;
        if(_device->CreateShaderResourceView((ID3D11Resource*)tex, null, &srv).FAILED)
        {
            tex->Release();
            return false;
        }
        // The game keeps ID3D11ShaderResourceView1 pointers in its textures; hand it the same kind.
        ID3D11ShaderResourceView* srv1 = null;
        var iid = IidSrv1;
        if(srv->QueryInterface(&iid, (void**)&srv1).FAILED || srv1 == null)
            srv1 = srv; // still works for binding
        else
            srv1->Release(); // keep it borrowed: same object as srv
        s.Tex = tex;
        s.Srv = srv;
        s.Srv1 = srv1;
        UploadAll(s);
        return true;
    }

    private static bool Attach(Session s, TextureResourceHandle* handle)
    {
        var kernel = handle->Texture;
        if(kernel == null || kernel->D3D11ShaderResourceView == null || kernel->ActualWidth != s.W || kernel->ActualHeight != s.H)
            return false;
        ((ResourceHandle*)handle)->IncRef();
        s.Handle = handle;
        s.Kernel = kernel;
        s.OrigSrv = kernel->D3D11ShaderResourceView;
        s.Srv1->AddRef();
        kernel->D3D11ShaderResourceView = s.Srv1;
        s.Attached = true;
        return true;
    }

    private static void Detach(Session s)
    {
        if(!s.Attached || s.Handle == null)
            return;
        if(s.Handle->Texture == s.Kernel && s.Kernel != null && s.Kernel->D3D11ShaderResourceView == s.Srv1)
        {
            s.Kernel->D3D11ShaderResourceView = s.OrigSrv;
            s.Srv1->Release();
        }
        ((ResourceHandle*)s.Handle)->DecRef();
        s.Handle = null;
        s.Kernel = null;
        s.OrigSrv = null;
        s.Attached = false;
    }

    private static void LetGo(nint handle) => ((ResourceHandle*)handle)->DecRef();

    private void EndSession(Session s)
    {
        Detach(s);
        if(s.Loading is not null)
        {
            // Still reading: drop the hold once it's done (it holds a reference to the texture).
            var handle = s.Handle;
            s.Handle = null;
            if(handle != null)
            {
                // Letting go earlier could pull the texture away in the middle of the reading.
                var held = (nint)handle;
                s.Loading.ContinueWith(_ => Brio.Framework.RunOnFrameworkThread(() => LetGo(held)));
            }
        }
        // The window may have put it in this frame's drawing already: let go of it a few frames later.
        nint srv = (nint)s.Srv, tex = (nint)s.Tex;
        if(srv != 0 || tex != 0)
        {
            if(_closing)
                Release(srv, tex);
            else
                _ = Brio.Framework.RunOnTick(() => Release(srv, tex), delayTicks: 3);
        }
        s.Srv = null; s.Srv1 = null; s.Tex = null;
        _sessions.Remove(s.FileName);
    }

    private bool _closing;
    private Session? _drawn; // the one whose picture was in the window this frame

    private static void Release(nint srv, nint tex)
    {
        if(srv != 0) ((ID3D11ShaderResourceView*)srv)->Release();
        if(tex != 0) ((ID3D11Texture2D*)tex)->Release();
    }

    private void EndAll()
    {
        foreach(var s in new List<Session>(_sessions.Values))
            EndSession(s);
        _sessions.Clear();
    }

    /// <summary>After a redraw the character gets a new texture object; move the paint over to it.</summary>
    private void Reattach()
    {
        if((DateTime.Now - _lastReattach).TotalSeconds < 0.5 || _sessions.Count == 0)
            return;
        _lastReattach = DateTime.Now;

        var current = ListTextures();
        foreach(var s in _sessions.Values)
        {
            if(!s.Ready)
                continue;
            var match = current.Find(e => e.FileName == s.FileName);
            if(match.Handle == 0)
                continue; // not on this actor (or another actor uses it): leave it be
            if(s.Attached && (nint)s.Handle == match.Handle && s.Kernel == ((TextureResourceHandle*)match.Handle)->Texture
               && s.Kernel->D3D11ShaderResourceView == s.Srv1)
                continue;
            Detach(s);
            if(Attach(s, (TextureResourceHandle*)match.Handle))
            {
                s.Error = null; // (it was the wrong size for a moment: all good again)
                Brio.Log.Debug($"[Paint] Put the paint back on {s.FileName} after a redraw.");
            }
            else if(s.Error is null) // once, not twice a second
            {
                var k = ((TextureResourceHandle*)match.Handle)->Texture;
                s.Error = k != null && (k->ActualWidth != s.W || k->ActualHeight != s.H)
                    ? $"The game loaded a different size of this texture ({k->ActualWidth}x{k->ActualHeight} instead of {s.W}x{s.H}). Close it and start again (your strokes on it are lost)."
                    : "Couldn't put the paint back on after a redraw. Close it and start again.";
                Brio.Log.Info($"[Paint] {s.FileName}: {s.Error}");
            }
        }
    }

    // ---------- Uploading ----------

    private void UploadAll(Session s)
    {
        s.Dirty = new Rect { X0 = 0, Y0 = 0, X1 = s.W, Y1 = s.H };
        Flush(s, null);
    }

    private void UploadRegion(Session s, Rect r, byte[] source, int sourceWidth, int sx, int sy)
    {
        if(r.IsEmpty || s.Tex == null)
            return;
        var box = new D3D11_BOX { left = (uint)r.X0, top = (uint)r.Y0, front = 0, right = (uint)r.X1, bottom = (uint)r.Y1, back = 1 };
        fixed(byte* p = source)
            _context->UpdateSubresource((ID3D11Resource*)s.Tex, 0, &box, p + ((sy * sourceWidth) + sx) * 4, (uint)(sourceWidth * 4), 0);
    }

    /// <summary>Sends this frame's changes (and the "where am I painting" ring) to the GPU.</summary>
    private void Flush(Session s, Vector2? markerAt)
    {
        // Nothing painted and the ring still where it was: a 4K texture's smaller sizes don't have to be made again every frame.
        if(markerAt is { } still && _showMarker && s.Dirty.IsEmpty && !s.Marker.IsEmpty && s.MarkerAt == still && s.MarkerSize == _size)
            return;
        bool any = false;
        var redo = s.Dirty;
        redo.Add(s.Marker);
        if(!redo.IsEmpty)
        {
            UploadRegion(s, redo, s.Painted, s.W, redo.X0, redo.Y0);
            any = true;
        }
        s.Dirty = Rect.Empty;
        s.Marker = Rect.Empty;

        if(markerAt is { } at && _showMarker)
        {
            float radius = MathF.Max(6f, _size / 2f);
            float thick = MathF.Max(2f, radius * 0.15f);
            var r = Rect.Around(at, radius + thick, s.W, s.H);
            if(!r.IsEmpty)
            {
                var buf = new byte[r.W * r.H * 4];
                for(int y = 0; y < r.H; y++)
                    Buffer.BlockCopy(s.Painted, (((r.Y0 + y) * s.W) + r.X0) * 4, buf, y * r.W * 4, r.W * 4);
                for(int y = 0; y < r.H; y++)
                {
                    for(int x = 0; x < r.W; x++)
                    {
                        float d = Vector2.Distance(new Vector2(r.X0 + x + 0.5f, r.Y0 + y + 0.5f), at);
                        float a = 1f - Math.Clamp(MathF.Abs(d - radius) / thick, 0f, 1f);
                        if(a <= 0f) continue;
                        int i = ((y * r.W) + x) * 4;
                        buf[i + 0] = (byte)(buf[i + 0] + ((255 - buf[i + 0]) * a)); // B
                        buf[i + 1] = (byte)(buf[i + 1] + ((230 - buf[i + 1]) * a)); // G
                        buf[i + 2] = (byte)(buf[i + 2] * (1f - a));                   // R
                    }
                }
                UploadRegion(s, r, buf, r.W, 0, 0);
                s.Marker = r;
                s.MarkerAt = at;
                s.MarkerSize = _size;
                any = true;
            }
        }

        if(any && s.Srv != null)
            _context->GenerateMips(s.Srv);
    }

    /// <summary>
    /// The ring is really on the character, so it has to come off when the picture isn't drawn any more: the window closed or
    /// folded up, or the UI hidden for a shot. A stroke that was going on ends there too.
    /// </summary>
    private void PutAway(Session? drawn = null)
    {
        foreach(var s in _sessions.Values)
        {
            if(s == drawn || !s.Ready || s.Tex == null)
                continue;
            if(s.Stroking)
                EndStroke(s);
            if(!s.Marker.IsEmpty || !s.Dirty.IsEmpty)
                Flush(s, null);
        }
    }

    // Dalamud stops calling our drawing right after this.
    private void OnHideUi()
    {
        try { PutAway(); }
        catch(Exception ex) { Brio.Log.Debug(ex, "[Paint] Couldn't take the ring off."); }
    }

    // ---------- Painting ----------

    private static float Smooth(float t) => t * t * (3f - (2f * t));

    private void Stamp(Session s, Vector2 c)
    {
        float r = MathF.Max(0.5f, _size / 2f);
        float inner = r * (1f - _softness);
        var area = Rect.Around(c, r, s.W, s.H);
        if(area.IsEmpty)
            return;
        byte cb = (byte)Math.Clamp((_color.Z * 255f) + 0.5f, 0, 255);
        byte cg = (byte)Math.Clamp((_color.Y * 255f) + 0.5f, 0, 255);
        byte cr = (byte)Math.Clamp((_color.X * 255f) + 0.5f, 0, 255);

        for(int y = area.Y0; y < area.Y1; y++)
        {
            for(int x = area.X0; x < area.X1; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c);
                if(d > r) continue;
                float a = d <= inner ? 1f : 1f - Smooth(Math.Clamp((d - inner) / MathF.Max(0.001f, r - inner), 0f, 1f));
                a *= _strength;
                int idx = (y * s.W) + x;
                if(a <= s.StrokeMask[idx]) continue;
                s.StrokeMask[idx] = a;
                int i = idx * 4;
                if(s.IsDecal && !_erase)
                {
                    // Layer over what's there: color on top, more opaque where you paint.
                    float baseA = s.StrokeBase[i + 3] / 255f;
                    float outA = a + (baseA * (1f - a));
                    float k = outA <= 0f ? 1f : a / outA;
                    s.Painted[i + 0] = (byte)(s.StrokeBase[i + 0] + ((cb - s.StrokeBase[i + 0]) * k) + 0.5f);
                    s.Painted[i + 1] = (byte)(s.StrokeBase[i + 1] + ((cg - s.StrokeBase[i + 1]) * k) + 0.5f);
                    s.Painted[i + 2] = (byte)(s.StrokeBase[i + 2] + ((cr - s.StrokeBase[i + 2]) * k) + 0.5f);
                    s.Painted[i + 3] = (byte)Math.Clamp((outA * 255f) + 0.5f, 0f, 255f);
                    continue;
                }
                byte tb = _erase ? s.Original[i + 0] : cb;
                byte tg = _erase ? s.Original[i + 1] : cg;
                byte tr = _erase ? s.Original[i + 2] : cr;
                s.Painted[i + 0] = (byte)(s.StrokeBase[i + 0] + ((tb - s.StrokeBase[i + 0]) * a) + 0.5f);
                s.Painted[i + 1] = (byte)(s.StrokeBase[i + 1] + ((tg - s.StrokeBase[i + 1]) * a) + 0.5f);
                s.Painted[i + 2] = (byte)(s.StrokeBase[i + 2] + ((tr - s.StrokeBase[i + 2]) * a) + 0.5f);
                if(s.IsDecal) // erasing the face paint layer brings its see-through back too
                    s.Painted[i + 3] = (byte)(s.StrokeBase[i + 3] + ((s.Original[i + 3] - s.StrokeBase[i + 3]) * a) + 0.5f);
                // (the skin and other textures keep their alpha)
            }
        }
        s.Dirty.Add(area);
        s.StrokeRect.Add(area);
    }

    private void BeginStroke(Session s, Vector2 at)
    {
        Buffer.BlockCopy(s.Painted, 0, s.StrokeBase, 0, s.Painted.Length);
        s.Stroking = true;
        s.StrokeRect = Rect.Empty;
        s.LastStamp = at;
        Stamp(s, at);
    }

    private void ContinueStroke(Session s, Vector2 at)
    {
        float spacing = MathF.Max(0.75f, _size * 0.15f);
        var delta = at - s.LastStamp;
        float dist = delta.Length();
        if(dist < spacing)
            return;
        int steps = (int)(dist / spacing);
        for(int i = 1; i <= steps; i++)
            Stamp(s, s.LastStamp + (delta * (i / (float)steps)));
        s.LastStamp = at;
    }

    private void EndStroke(Session s)
    {
        s.Stroking = false;
        var r = s.StrokeRect;
        if(r.IsEmpty)
            return;
        Remember(s, new UndoStep(r, Crop(s.StrokeBase, s.W, r)));
        s.Redo.Clear();
        for(int y = r.Y0; y < r.Y1; y++)
            Array.Clear(s.StrokeMask, (y * s.W) + r.X0, r.W);
    }

    /// <summary>40 steps back, or less when they're big: a whole 4K texture is 64 MB per step.</summary>
    private static void Remember(Session s, UndoStep step)
    {
        const long most = 384L * 1024 * 1024;
        s.Undo.Add(step);
        long size = 0;
        foreach(var old in s.Undo)
            size += old.Pixels.Length;
        while(s.Undo.Count > 1 && (s.Undo.Count > 40 || size > most))
        {
            size -= s.Undo[0].Pixels.Length;
            s.Undo.RemoveAt(0);
        }
    }

    private static byte[] Crop(byte[] src, int w, Rect r)
    {
        var buf = new byte[r.W * r.H * 4];
        for(int y = 0; y < r.H; y++)
            Buffer.BlockCopy(src, (((r.Y0 + y) * w) + r.X0) * 4, buf, y * r.W * 4, r.W * 4);
        return buf;
    }

    private static void Paste(byte[] dst, int w, Rect r, byte[] pixels)
    {
        for(int y = 0; y < r.H; y++)
            Buffer.BlockCopy(pixels, y * r.W * 4, dst, (((r.Y0 + y) * w) + r.X0) * 4, r.W * 4);
    }

    private static void Step(Session s, List<UndoStep> from, List<UndoStep> to)
    {
        if(from.Count == 0 || s.Stroking) // finish the stroke first
            return;
        var step = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(new UndoStep(step.Area, Crop(s.Painted, s.W, step.Area)));
        Paste(s.Painted, s.W, step.Area, step.Pixels);
        s.Dirty.Add(step.Area);
    }

    private void ResetPaint(Session s)
    {
        var all = new Rect { X0 = 0, Y0 = 0, X1 = s.W, Y1 = s.H };
        Remember(s, new UndoStep(all, (byte[])s.Painted.Clone()));
        s.Redo.Clear();
        Buffer.BlockCopy(s.Original, 0, s.Painted, 0, s.Original.Length);
        s.Dirty.Add(all);
    }

    private static void EmptyLayer(Session s)
    {
        var all = new Rect { X0 = 0, Y0 = 0, X1 = s.W, Y1 = s.H };
        Remember(s, new UndoStep(all, (byte[])s.Painted.Clone()));
        s.Redo.Clear();
        for(int i = 0; i < s.Painted.Length; i += 4)
        {
            s.Painted[i + 0] = 255; s.Painted[i + 1] = 255; s.Painted[i + 2] = 255; s.Painted[i + 3] = 0;
        }
        s.Dirty.Add(all);
    }

    private string SaveTex(Session s)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "BillyBrio Paint");
        Directory.CreateDirectory(folder);
        var name = Path.GetFileNameWithoutExtension(Short(s.FileName));
        // Lots of sculpts call their texture the same: the next character's paint used to replace this one's.
        var path = s.SavedAs ?? Path.Combine(folder, $"{name}_painted.tex");
        for(int n = 2; s.SavedAs is null && File.Exists(path); n++)
            path = Path.Combine(folder, $"{name}_painted {n}.tex");
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        // Uncompressed B8G8R8A8 .tex (format 0x1450), one mip level.
        bw.Write(0x00800000u);
        bw.Write(0x1450u);
        bw.Write((ushort)s.W);
        bw.Write((ushort)s.H);
        bw.Write((ushort)1);
        bw.Write((byte)1);
        bw.Write((byte)0);
        bw.Write(0u); bw.Write(1u); bw.Write(2u);
        bw.Write(80u);
        for(int i = 1; i < 13; i++) bw.Write(0u);
        bw.Write(s.Painted);
        s.SavedAs = path;
        return path;
    }

    // ---------- Frame ----------

    private void OnDraw()
    {
        try
        {
            if(!_gPoseService.IsGPosing)
            {
                if(_sessions.Count > 0)
                {
                    EndAll();
                    Brio.Log.Info("[Paint] Left GPose: every painted texture is back to normal.");
                }
                _open = false;
                return;
            }

            if(_sessions.Count > 0)
                foreach(var s in new List<Session>(_sessions.Values))
                    FinishLoading(s);
            Reattach();

            if(_screenPick is { IsCompleted: true } pick)
            {
                _screenPick = null;
                if(pick.IsCompletedSuccessfully && pick.Result is { } c)
                {
                    _color = c;
                    _erase = false;
                    _message = $"Picked {(int)(c.X * 255):X2}{(int)(c.Y * 255):X2}{(int)(c.Z * 255):X2} from the screen.";
                }
                else
                {
                    _message = "Couldn't read the screen there.";
                    if(pick.Exception is { } ex)
                        Brio.Log.Debug(ex, "[Paint] Color dropper failed.");
                }
            }

            _drawn = null;
            bool hidden = global::Brio.UI.UIManager.HiddenWithGame; // (BillyDrop keeps us drawing then)
            if(_open && !hidden)
                DrawWindow();
            PutAway(_drawn);
            if(_open && !hidden && _pickingScreen)
                DrawScreenPicker();
            else
                _pickingScreen = false;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Paint] Something went wrong; putting the original textures back.");
            EndAll();
            _open = false;
        }
    }

    /// <summary>A see-through layer over the whole game: the next click reads the color under the mouse.</summary>
    private void DrawScreenPicker()
    {
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(vp.Pos);
        ImGui.SetNextWindowSize(vp.Size);
        ImGui.SetNextWindowFocus();
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollWithMouse;
        if(ImGui.Begin("###billybrio_paint_dropper", flags))
        {
            var mouse = ImGui.GetIO().MousePos;
            var dl = ImGui.GetWindowDrawList();
            uint dark = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.85f));
            uint light = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f));
            dl.AddCircle(mouse, 9f, dark, 24, 3f);
            dl.AddCircle(mouse, 9f, light, 24, 1.5f);
            dl.AddLine(mouse + new Vector2(-16, 0), mouse + new Vector2(-11, 0), light, 1.5f);
            dl.AddLine(mouse + new Vector2(11, 0), mouse + new Vector2(16, 0), light, 1.5f);
            dl.AddLine(mouse + new Vector2(0, -16), mouse + new Vector2(0, -11), light, 1.5f);
            dl.AddLine(mouse + new Vector2(0, 11), mouse + new Vector2(0, 16), light, 1.5f);
            ImGui.SetTooltip("Click anywhere to pick that color\nRight-click or Esc to cancel");

            if(ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _pickingScreen = false;
                _screenPick = ReadScreenColor(mouse - vp.Pos, vp.Size, vp.ID);
                _message = "Reading the color...";
            }
            else if(ImGui.IsMouseClicked(ImGuiMouseButton.Right) || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                _pickingScreen = false;
            }
        }
        ImGui.End();
    }

    /// <summary>The game's picture (without any windows) around that point, averaged over 3x3 pixels.</summary>
    private async Task<Vector3?> ReadScreenColor(Vector2 at, Vector2 size, uint viewportId)
    {
        if(size.X < 4 || size.Y < 4)
            return null;
        var uv0 = Vector2.Clamp((at - Vector2.One) / size, Vector2.Zero, Vector2.One);
        var uv1 = Vector2.Clamp((at + (Vector2.One * 2f)) / size, Vector2.Zero, Vector2.One);
        using var shot = await _textures.CreateFromImGuiViewportAsync(new ImGuiViewportTextureArgs
        {
            ViewportId = viewportId,
            TakeBeforeImGuiRender = true,
            Uv0 = uv0,
            Uv1 = uv1,
        });
        var (spec, raw) = await _readback.GetRawImageAsync(shot, new TextureModificationArgs { DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM }, leaveWrapOpen: true);
        int pitch = spec.Pitch > 0 ? spec.Pitch : spec.Width * 4;
        float r = 0, g = 0, b = 0;
        int n = 0;
        for(int y = 0; y < spec.Height; y++)
        {
            for(int x = 0; x < spec.Width; x++)
            {
                int i = (y * pitch) + (x * 4);
                if(i + 2 >= raw.Length) continue;
                b += raw[i]; g += raw[i + 1]; r += raw[i + 2];
                n++;
            }
        }
        if(n == 0)
            return null;
        return new Vector3(r / n / 255f, g / n / 255f, b / n / 255f);
    }

    private void DrawWindow()
    {
        ImGui.SetNextWindowSize(new Vector2(720, 760) * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        if(!ImGui.Begin("BillyBrio Paint###billybrio_paint", ref _open, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            ImGui.End();
            return;
        }

        try
        {
            DrawWindowContents();
        }
        finally
        {
            ImGui.End();
        }
    }

    /// <summary>Ctrl+Z in Paint's window takes back paint, and leaves your pose alone.</summary>
    public static bool HasUndoKeys => Environment.TickCount64 - s_focusedAt < 150;
    private static long s_focusedAt = -1000;

    private void DrawWindowContents()
    {
        if(_sessions.Count > 0 && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            s_focusedAt = Environment.TickCount64;

        ImGui.TextUnformatted(_actor is null ? "No actor picked." : $"Painting on: {_actorName}");
        ImGui.SameLine();
        if(ImGui.SmallButton("Use selected actor"))
            UseSelectedActor();
        ImGui.TextDisabled("GPose only: leaving GPose puts every texture back to normal.");

        var textures = ListTextures();
        // Only color textures: no normal maps, masks and so on.
        var shown = textures.FindAll(LooksLikeColor);
        if(_pickedFile is null || !shown.Exists(e => e.FileName == _pickedFile))
        {
            // 1. what you picked last time for this character
            TexEntry best = default;
            var picks = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.PaintPicks;
            if(picks is not null && picks.TryGetValue(_actorName, out var remembered))
                best = shown.Find(e => Short(e.FileName).Equals(remembered, StringComparison.OrdinalIgnoreCase));
            // 2. the color texture of the face's skin material (what makeup replaces), modded before vanilla
            if(best.Handle == 0)
                foreach(var e in shown)
                {
                    if(!e.IsFace || !e.IsSkinColor)
                        continue;
                    if(best.Handle == 0 || (e.Modded && !best.Modded))
                        best = e;
                }
            // 3. any face color texture, modded first
            if(best.Handle == 0)
                foreach(var e in shown)
                {
                    if(!e.IsFace || !LooksLikeColor(e))
                        continue;
                    if(best.Handle == 0 || (e.Modded && !best.Modded))
                        best = e;
                }
            _pickedFile = best.Handle != 0 ? best.FileName : shown.Count > 0 ? shown[0].FileName : null;
            _zoom = -1f; // (another size: the last one's zoom could leave it out of view)
        }
        var picked = shown.Find(e => e.FileName == _pickedFile);
        if(_hasHuman && !textures.Exists(e => e.IsDecal))
            ImGui.TextDisabled("Want to paint one side only? The face texture is mirrored. Give this character any face paint\n(Appearance / Glamourer), then pick \"Face paint layer\" here and press \"Empty layer\".");
        else if(picked.Handle != 0 && picked.IsFace && !picked.IsDecal)
            ImGui.TextDisabled("This face texture is mirrored: paint shows on both sides. For one side only, pick \"Face paint layer\".");

        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("###paint_tex", picked.Handle != 0 ? picked.Label : "(nothing to paint)"))
        {
            foreach(var e in shown)
            {
                bool painting = _sessions.ContainsKey(e.FileName);
                if(ImGui.Selectable($"{(painting ? "● " : "")}{e.Label}{(e.IsSkinColor ? " · skin" : "")}###{e.FileName}", e.FileName == _pickedFile))
                {
                    _pickedFile = e.FileName;
                    _zoom = -1f;
                    var config = global::Brio.Config.ConfigurationService.Instance;
                    if(config is not null && _actorName.Length > 0)
                    {
                        config.Configuration.Interface.PaintPicks[_actorName] = Short(e.FileName);
                        config.Save();
                    }
                }
            }
            ImGui.EndCombo();
        }
        ImGui.TextDisabled("Tip: hover the picture once you start. If the cyan ring doesn't show on the character, it's the wrong texture: pick another.");

        if(picked.Handle == 0)
        {
            ImGui.TextWrapped(_actor is null
                ? "Pick an actor in BillyBrio and press \"Use selected actor\"."
                : "No color textures found on this actor.");
            return;
        }

        if(!_sessions.TryGetValue(picked.FileName, out var s))
        {
            if(ImGui.Button("Start painting this texture"))
                StartSession(picked);
            if(_message.Length > 0)
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.6f, 1f), _message);
            return;
        }

        if(s.Error is not null)
        {
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.6f, 1f), s.Error);
            if(ImGui.Button("Close this texture"))
                EndSession(s);
            return;
        }
        if(!s.Ready)
        {
            ImGui.TextUnformatted("Reading the texture...");
            return;
        }

        DrawToolbar(s);
        if(s.Srv != null) // (not when Stop was just pressed)
            DrawCanvas(s);
    }

    private void DrawToolbar(Session s)
    {
        ImGui.ColorEdit3("###paint_color", ref _color, ImGuiColorEditFlags.NoInputs);
        ImGui.SameLine();
        if(ImGui.Button(_pickingScreen ? "Click on the screen..." : "Dropper"))
            _pickingScreen = !_pickingScreen;
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Pick a color from anywhere on the screen (your character, the world, anything),\ne.g. to cover something up with the skin color right next to it.\nIt reads the finished picture, so lighting is included.\n(Alt+click on the flat picture picks from the texture itself.)");
        ImGui.SameLine();
        if(ImGui.RadioButton("Paint", !_erase)) _erase = false;
        ImGui.SameLine();
        if(ImGui.RadioButton("Erase (back to original)", _erase)) _erase = true;
        ImGui.SameLine();
        ImBrio.Checkbox("Show where on the character", ref _showMarker);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("While your mouse is over the picture, a cyan ring shows on the character\nwhere the brush is. It isn't painted in.");

        float third = (ImGui.GetContentRegionAvail().X - (ImGui.GetStyle().ItemSpacing.X * 2)) / 3f;
        ImGui.SetNextItemWidth(third);
        ImBrio.FillSlider("###paint_size", ref _size, 1f, 256f, "Size %.0f", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(third);
        ImBrio.FillSlider("###paint_soft", ref _softness, 0f, 1f, "Softness %.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(third);
        ImBrio.FillSlider("###paint_strength", ref _strength, 0.02f, 1f, "Strength %.2f", ImGuiSliderFlags.AlwaysClamp);

        using(Dalamud.Interface.Utility.Raii.ImRaii.Disabled(s.Undo.Count == 0))
            if(ImGui.Button("Undo"))
                Step(s, s.Undo, s.Redo);
        ImGui.SameLine();
        using(Dalamud.Interface.Utility.Raii.ImRaii.Disabled(s.Redo.Count == 0))
            if(ImGui.Button("Redo"))
                Step(s, s.Redo, s.Undo);
        ImGui.SameLine();
        if(ImGui.Button("Fit"))
            _zoom = -1f;
        ImGui.SameLine();
        if(ImGui.Button("Clear paint"))
            ResetPaint(s);
        if(s.IsDecal)
        {
            ImGui.SameLine();
            if(ImGui.Button("Empty layer"))
                EmptyLayer(s);
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Wipes the face paint off this layer so you start from a clean face\n(only while you're in GPose, like everything here).");
        }
        ImGui.SameLine();
        if(ImGui.Button("Save as .tex"))
        {
            try
            {
                var path = SaveTex(s);
                _message = $"Saved: {path}";
                Brio.Log.Info($"[Paint] Saved {path}");
            }
            catch(Exception ex)
            {
                _message = $"Couldn't save: {ex.Message}";
            }
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Saves the painted texture to Downloads\\BillyBrio Paint, e.g. to make it a mod later.\nIt doesn't change your mods.");
        ImGui.SameLine();
        if(ImGui.Button("Stop (put original back)"))
        {
            EndSession(s);
            return;
        }

        ImGui.TextDisabled("Left-drag: paint · Alt+click: pick a color · Wheel: zoom · Right-drag: move · Ctrl+Z / Ctrl+Y");
        if(_message.Length > 0)
            ImGui.TextDisabled(_message);
    }

    private void DrawCanvas(Session s)
    {
        var avail = ImGui.GetContentRegionAvail();
        if(avail.X < 50 || avail.Y < 50)
            return;
        _drawn = s;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("###paint_canvas", avail, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();
        var io = ImGui.GetIO();

        if(_zoom <= 0f)
        {
            _zoom = MathF.Min(avail.X / s.W, avail.Y / s.H);
            _pan = (avail - new Vector2(s.W, s.H) * _zoom) / 2f;
        }

        var mouse = io.MousePos;
        Vector2 texel = (mouse - origin - _pan) / _zoom;

        if(hovered && io.MouseWheel != 0f)
        {
            _zoom = Math.Clamp(_zoom * (io.MouseWheel > 0 ? 1.2f : 1f / 1.2f), 0.05f, 32f);
            _pan = mouse - origin - (texel * _zoom);
            texel = (mouse - origin - _pan) / _zoom;
        }
        if(active && (ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsMouseDown(ImGuiMouseButton.Middle)))
            _pan += io.MouseDelta;

        bool inside = texel.X >= 0 && texel.Y >= 0 && texel.X < s.W && texel.Y < s.H;

        if(ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && io.KeyCtrl)
        {
            if(ImGui.IsKeyPressed(ImGuiKey.Z)) Step(s, s.Undo, s.Redo);
            if(ImGui.IsKeyPressed(ImGuiKey.Y)) Step(s, s.Redo, s.Undo);
        }

        if(hovered && io.KeyAlt && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && inside)
        {
            int i = (((int)texel.Y * s.W) + (int)texel.X) * 4;
            _color = new Vector3(s.Painted[i + 2] / 255f, s.Painted[i + 1] / 255f, s.Painted[i + 0] / 255f);
            _erase = false; // you picked a color to paint with, like the dropper
        }
        else if(!io.KeyAlt && ImGui.IsMouseDown(ImGuiMouseButton.Left) && (active || s.Stroking))
        {
            if(!s.Stroking)
            {
                if(hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    BeginStroke(s, texel);
            }
            else
            {
                ContinueStroke(s, texel);
            }
        }
        if(s.Stroking && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            EndStroke(s);

        var dl = ImGui.GetWindowDrawList();
        dl.PushClipRect(origin, origin + avail, true);
        dl.AddRectFilled(origin, origin + avail, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.08f, 1f)));
        var p0 = origin + _pan;
        var p1 = p0 + (new Vector2(s.W, s.H) * _zoom);
        dl.AddImage(new ImTextureID((nint)s.Srv), p0, p1);
        dl.AddRect(p0, p1, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.25f)));
        if(hovered)
        {
            float r = MathF.Max(1f, _size / 2f * _zoom);
            dl.AddCircle(mouse, r, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.8f)), 48, 3f);
            dl.AddCircle(mouse, r, ImGui.GetColorU32(new Vector4(0.3f, 0.95f, 1f, 1f)), 48, 1.5f);
        }
        dl.PopClipRect();

        Flush(s, hovered && inside && !io.KeyAlt && !FlatBackgroundRenderer.IsCapturing ? texel : null); // the ring is never in a shot
    }

    public void Dispose()
    {
        _pluginInterface.UiBuilder.Draw -= OnDraw;
        _pluginInterface.UiBuilder.HideUi -= OnHideUi;
        _closing = true;
        try { EndAll(); } catch { }
        if(_context != null) _context->Release();
        if(_device != null) _device->Release();
        _context = null; _device = null;
        Instance = null;
        GC.SuppressFinalize(this);
    }
}
