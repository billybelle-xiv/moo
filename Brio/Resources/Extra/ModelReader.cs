using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Data.Parsing;
using Lumina.Data.Parsing.Layer;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Brio.Resources.Extra;

/// <summary>BillyBrio: reads models (and groups of models) from the game's files, for <see cref="ModelPicture"/>. Safe on several threads.</summary>
public sealed class ModelReader(IDataManager dataManager)
{
    private const int MostTriangles = 400_000;
    public const string Creature = "creature:"; // see CreatureCatalog

    private readonly ConcurrentDictionary<string, ModelPicture.Paint?> _paints = new(StringComparer.Ordinal);

    /// <summary>Everything a model or group is made of. Empty when there's nothing to draw.</summary>
    public List<ModelPicture.Part> Read(string path)
    {
        var parts = Read(path, false);
        return parts.Count > 0 ? parts : Read(path, true); // nothing solid: then it's water, glass, fog or a light beam
    }

    private List<ModelPicture.Part> Read(string path, bool thin)
    {
        var parts = new List<ModelPicture.Part>();
        int room = MostTriangles;
        if(path.StartsWith(Creature, StringComparison.Ordinal))
            ReadCreature(path[Creature.Length..].Split('/'), parts, ref room, thin);
        else if(path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase))
            ReadGroup(path, Matrix4x4.Identity, parts, ref room, 0, thin);
        else if(path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            ReadModel(path, Matrix4x4.Identity, parts, ref room, thin);
        return parts;
    }

    private void ReadGroup(string path, Matrix4x4 place, List<ModelPicture.Part> parts, ref int room, int depth, bool thin)
    {
        if(depth > 4 || !dataManager.FileExists(path) || dataManager.GetFile<SgbFile>(path) is not { LayerGroups: { } groups })
            return;
        foreach(var group in groups)
        {
            foreach(var layer in group.Layers ?? [])
            {
                foreach(var thing in layer.InstanceObjects ?? [])
                {
                    if(room <= 0)
                        return;
                    // (whether it's visible says nothing in here: every piece of a group is written down as hidden)
                    if(thing.Object is LayerCommon.BGInstanceObject model && !string.IsNullOrEmpty(model.AssetPath))
                        ReadModel(model.AssetPath, Spot(thing.Transform) * place, parts, ref room, thin);
                    else if(thing.Object is LayerCommon.SharedGroupInstanceObject inner && !string.IsNullOrEmpty(inner.AssetPath))
                        ReadGroup(inner.AssetPath, Spot(thing.Transform) * place, parts, ref room, depth + 1, thin);
                }
            }
        }
    }

    internal static Matrix4x4 Spot(Lumina.Data.Parsing.Common.Transformation t)
        => Matrix4x4.CreateScale(t.Scale.X, t.Scale.Y, t.Scale.Z)
            * Matrix4x4.CreateRotationX(t.Rotation.X) * Matrix4x4.CreateRotationY(t.Rotation.Y) * Matrix4x4.CreateRotationZ(t.Rotation.Z)
            * Matrix4x4.CreateTranslation(t.Translation.X, t.Translation.Y, t.Translation.Z);

    // ---------- Monsters, mounts and minions ----------

    private static readonly string[] s_wornParts = ["met", "top", "glv", "dwn", "sho"];

    private void ReadCreature(string[] what, List<ModelPicture.Part> parts, ref int room, bool thin)
    {
        if(what.Length < 4 || !int.TryParse(what[1], out var id))
            return;
        if(what[0] == "3")
        {
            if(!int.TryParse(what[2], out var body) || !int.TryParse(what[3], out var color))
                return;
            var folder = $"chara/monster/m{id:0000}/obj/body/b{body:0000}";
            var (materials, shown) = LookOf(folder, $"{folder}/b{body:0000}.imc", 0, color);
            ReadModel($"{folder}/model/m{id:0000}b{body:0000}.mdl", Matrix4x4.Identity, parts, ref room, thin, materials, shown);
            return;
        }
        for(int i = 0; i < s_wornParts.Length && i + 2 < what.Length; i++)
        {
            var piece = what[i + 2].Split('.');
            if(piece.Length != 2 || !int.TryParse(piece[0], out var set) || !int.TryParse(piece[1], out var color) || set == 0)
                continue;
            var folder = $"chara/demihuman/d{id:0000}/obj/equipment/e{set:0000}";
            var (materials, shown) = LookOf(folder, $"{folder}/e{set:0000}.imc", i, color);
            ReadModel($"{folder}/model/d{id:0000}e{set:0000}_{s_wornParts[i]}.mdl", Matrix4x4.Identity, parts, ref room, thin, materials, shown);
        }
    }

    private const int AllParts = 0x3FF;

    /// <summary>The folder with this coloring's materials, and which optional parts (horns, a saddle) it has. A small list next to the model says so.</summary>
    private (string Materials, int Shown) LookOf(string folder, string list, int part, int color)
    {
        var (material, shown) = dataManager.FileExists(list) && dataManager.GetFile<Lumina.Data.FileResource>(list) is { } file
            ? VariantOf(file.Data, part, color) : (1, AllParts);
        return ($"{folder}/material/v{material:0000}", shown);
    }

    internal static (int Material, int Shown) VariantOf(ReadOnlySpan<byte> list, int part, int color)
    {
        if(list.Length < 4)
            return (1, AllParts);
        int colors = BinaryPrimitives.ReadUInt16LittleEndian(list), has = BinaryPrimitives.ReadUInt16LittleEndian(list[2..]);
        int parts = BitOperations.PopCount((uint)has);
        // (one part: that's the one, whatever its number is)
        int at = parts <= 1 ? 0 : BitOperations.PopCount((uint)(has & ((1 << part) - 1)));
        int row = color >= 1 && color <= colors ? color : 0; // the first row is for everything that isn't in the list
        int spot = 4 + (((row * Math.Max(1, parts)) + at) * 6);
        return spot + 6 > list.Length ? (1, AllParts)
            : (Math.Max((byte)1, list[spot]), BinaryPrimitives.ReadUInt16LittleEndian(list[(spot + 2)..]) & AllParts);
    }

    /// <summary>The triangles of a mesh without the optional parts this one doesn't have.</summary>
    private static int[] Visible(MdlFile model, MdlStructs.MeshStruct mesh, int[] triangles, int shown)
    {
        if(shown == AllParts || mesh.SubMeshCount == 0 || model.AttributeNameOffsets.Length == 0)
            return triangles;
        uint hidden = 0;
        for(int a = 0; a < Math.Min(32, model.AttributeNameOffsets.Length); a++)
        {
            // "atr_bv_a" to "atr_bv_j": those are the optional ones.
            var name = Text(model.Strings, model.AttributeNameOffsets[a]);
            if(name.Length == 8 && name.StartsWith("atr_", StringComparison.Ordinal) && name[5] == 'v' && name[6] == '_' && name[7] is >= 'a' and <= 'j' && (shown & (1 << (name[7] - 'a'))) == 0)
                hidden |= 1u << a;
        }
        if(hidden == 0)
            return triangles;
        var kept = new List<int>(triangles.Length);
        for(int s = mesh.SubMeshIndex; s < mesh.SubMeshIndex + mesh.SubMeshCount && s < model.Submeshes.Length; s++)
        {
            var piece = model.Submeshes[s];
            if((piece.AttributeIndexMask & hidden) != 0)
                continue;
            long from = (long)piece.IndexOffset - mesh.StartIndex, to = Math.Min(from + piece.IndexCount, triangles.Length);
            for(long i = Math.Max(0, from); i < to; i++)
                kept.Add(triangles[i]);
        }
        return [.. kept];
    }

    private void ReadModel(string path, Matrix4x4 place, List<ModelPicture.Part> parts, ref int room, bool thin, string materials = "", int shown = AllParts)
    {
        if(!dataManager.FileExists(path) || dataManager.GetFile<MdlFile>(path) is not { } model || model.Lods.Length == 0)
            return;

        var data = model.Data;
        var near = model.Lods[0];
        uint vertices = model.FileHeader.VertexOffset[0], indices = model.FileHeader.IndexOffset[0];
        foreach(int m in Meshes(model, near, thin))
        {
            var mesh = model.Meshes[m];
            if(room <= 0 || mesh.VertexCount == 0 || mesh.IndexCount < 3 || m >= model.VertexDeclarations.Length)
                continue;

            var points = new Vector3[mesh.VertexCount];
            var uvs = new Vector2[mesh.VertexCount];
            bool hasPoints = false;
            foreach(var part in model.VertexDeclarations[m].VertexElements)
            {
                // 0 = where, 4 = which spot of the texture
                if(part.Stream >= 3 || part.Usage is not (0 or 4) || (part.Usage == 4 && part.UsageIndex != 0))
                    continue;
                long start = (long)vertices + mesh.VertexBufferOffset[part.Stream] + part.Offset;
                int step = mesh.VertexBufferStride[part.Stream];
                for(int v = 0; v < points.Length; v++)
                {
                    var value = Value(data, start + ((long)v * step), part.Type);
                    if(part.Usage == 0)
                        points[v] = Vector3.Transform(new Vector3(value.X, value.Y, value.Z), place);
                    else
                        uvs[v] = new Vector2(value.X, value.Y);
                }
                hasPoints |= part.Usage == 0;
            }
            if(!hasPoints)
                continue;

            var triangles = Triangles(data, (long)indices + ((long)mesh.StartIndex * 2), (int)Math.Min(mesh.IndexCount, int.MaxValue / 4), points.Length);
            if(triangles.Length > 0)
                triangles = Visible(model, mesh, triangles, shown);
            if(triangles.Length == 0)
                continue;
            room -= triangles.Length / 3;
            parts.Add(new ModelPicture.Part(points, uvs, triangles, PaintOf(model, mesh.MaterialIndex, materials)));
        }
    }

    private static IEnumerable<int> Meshes(MdlFile model, MdlStructs.LodStruct near, bool thin)
    {
        var ranges = new List<(int Start, int Count)>();
        if(!thin)
            ranges.Add((near.MeshIndex, near.MeshCount));
        else
        {
            ranges.Add((near.WaterMeshIndex, near.WaterMeshCount));
            ranges.Add((near.VerticalFogMeshIndex, near.VerticalFogMeshCount));
            if(model.ExtraLods is { Length: > 0 } extra)
            {
                ranges.Add((extra[0].GlassMeshIndex, extra[0].GlassMeshCount));
                ranges.Add((extra[0].LightShaftMeshIndex, extra[0].LightShaftMeshCount));
            }
        }
        foreach(var (start, count) in ranges)
            for(int m = start; m < start + count && m < model.Meshes.Length; m++)
                yield return m;
    }

    internal static int[] Triangles(ReadOnlySpan<byte> data, long start, int count, int points)
    {
        count -= count % 3;
        if(start < 0 || count <= 0 || start + ((long)count * 2) > data.Length)
            return [];
        var list = new int[count];
        for(int i = 0; i < count; i++)
        {
            int at = BinaryPrimitives.ReadUInt16LittleEndian(data[((int)start + (i * 2))..]);
            if(at >= points)
                return []; // not what we think it is
            list[i] = at;
        }
        return list;
    }

    /// <summary>One value of a point, in the ways the game writes them.</summary>
    internal static Vector4 Value(ReadOnlySpan<byte> data, long start, byte type)
    {
        int length = type switch { 0 => 4, 1 => 8, 2 => 12, 3 => 16, 5 or 8 => 4, 6 or 9 or 13 or 16 => 4, 7 or 10 or 14 or 17 => 8, _ => 0 };
        if(length == 0 || start < 0 || start + length > data.Length)
            return default;
        var d = data.Slice((int)start, length);
        return type switch
        {
            0 => new(F(d, 0), 0, 0, 0),
            1 => new(F(d, 0), F(d, 1), 0, 0),
            2 => new(F(d, 0), F(d, 1), F(d, 2), 1),
            3 => new(F(d, 0), F(d, 1), F(d, 2), F(d, 3)),
            5 => new(d[0], d[1], d[2], d[3]),
            8 => new Vector4(d[0], d[1], d[2], d[3]) / 255f,
            6 => new(S(d, 0), S(d, 1), 0, 0),
            7 => new(S(d, 0), S(d, 1), S(d, 2), S(d, 3)),
            9 => new Vector4(S(d, 0), S(d, 1), 0, 0) / 32767f,
            10 => new Vector4(S(d, 0), S(d, 1), S(d, 2), S(d, 3)) / 32767f,
            13 => new(H(d, 0), H(d, 1), 0, 0),
            14 => new(H(d, 0), H(d, 1), H(d, 2), H(d, 3)),
            16 => new(U(d, 0), U(d, 1), 0, 0),
            17 => new(U(d, 0), U(d, 1), U(d, 2), U(d, 3)),
            _ => default
        };

        static float F(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadSingleLittleEndian(d[(i * 4)..]);
        static float S(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadInt16LittleEndian(d[(i * 2)..]);
        static float U(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadUInt16LittleEndian(d[(i * 2)..]);
        static float H(ReadOnlySpan<byte> d, int i) => (float)BinaryPrimitives.ReadHalfLittleEndian(d[(i * 2)..]);
    }

    // ---------- Textures ----------

    private ModelPicture.Paint? PaintOf(MdlFile model, int material, string folder)
    {
        if(material >= model.MaterialNameOffsets.Length)
            return null;
        var path = Text(model.Strings, model.MaterialNameOffsets[material]);
        if(path.Length == 0)
            return null;
        if(path[0] == '/') // creatures: just the name, the folder depends on the coloring
        {
            if(folder.Length == 0)
                return null;
            path = folder + path;
            if(!dataManager.FileExists(path)) // not every coloring has its own of everything
                path = $"{path[..(folder.Length - 4)]}0001{path[folder.Length..]}";
        }

        if(_paints.Count > 600)
            _paints.Clear();
        return _paints.GetOrAdd(path, p =>
        {
            try
            {
                return ReadPaint(p);
            }
            catch(Exception) // it's just gray then
            {
                return null;
            }
        });
    }

    private ModelPicture.Paint? ReadPaint(string material)
    {
        if(!dataManager.FileExists(material) || dataManager.GetFile<MtrlFile>(material) is not { } file)
            return null;

        string? color = null;
        foreach(var sampler in file.Samplers)
            if(sampler.SamplerId is 0x1E6FEF9C or 0x115306BE && sampler.TextureIndex < file.TextureOffsets.Length)
                color = Text(file.Strings, file.TextureOffsets[sampler.TextureIndex].Offset);
        if(!Usable(color))
        {
            color = null;
            foreach(var texture in file.TextureOffsets)
            {
                var name = Text(file.Strings, texture.Offset);
                if(Usable(name) && (name.EndsWith("_d.tex", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_base.tex", StringComparison.OrdinalIgnoreCase)))
                {
                    color = name;
                    break;
                }
            }
        }
        if(color is null || dataManager.GetFile<TexFile>(color) is not { } tex)
            return null;

        // A small one is plenty.
        int mip = 0, most = Math.Max(1, tex.TextureBuffer.MipmapAllocations.Length);
        while(mip + 1 < most && Math.Max(tex.TextureBuffer.WidthOfMipmap(mip), tex.TextureBuffer.HeightOfMipmap(mip)) > 128)
            mip++;
        var small = tex.TextureBuffer.Filter(mip, 0, TexFile.TextureFormat.B8G8R8A8);
        return small.RawData.Length < small.Width * small.Height * 4 || small.Width * small.Height == 0 ? null
            : Smaller(small.Width, small.Height, small.RawData);

        bool Usable(string? name) => !string.IsNullOrEmpty(name) && !name.Contains("dummy", StringComparison.OrdinalIgnoreCase) && dataManager.FileExists(name);
    }

    // Some big ones come without smaller versions.
    internal static ModelPicture.Paint Smaller(int width, int height, byte[] bgra)
    {
        int step = 1;
        while(Math.Max(width, height) / step > 256)
            step *= 2;
        if(step == 1)
            return new ModelPicture.Paint(width, height, bgra);
        int w = Math.Max(1, width / step), h = Math.Max(1, height / step);
        var less = new byte[w * h * 4];
        for(int y = 0; y < h; y++)
            for(int x = 0; x < w; x++)
                Buffer.BlockCopy(bgra, ((y * step * width) + (x * step)) * 4, less, ((y * w) + x) * 4, 4);
        return new ModelPicture.Paint(w, h, less);
    }

    private static string Text(byte[] all, uint start)
    {
        if(start >= all.Length)
            return string.Empty;
        int end = Array.IndexOf(all, (byte)0, (int)start);
        return Encoding.UTF8.GetString(all, (int)start, (end < 0 ? all.Length : end) - (int)start);
    }
}
