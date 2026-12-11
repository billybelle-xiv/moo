// Expression sliders, ported from Ktisis (https://github.com/ktisis-tools/Ktisis, GPL-3.0):
//   Ktisis/Editor/Expressions/Handlers/ExpressionController.cs (blend math)
//   Ktisis/Data/Library/Expressions/*.json (slider data, in Resources/Embedded/Data/Expressions)
// Ktisis applies a slider once to a frozen pose. Brio rebuilds the pose every frame,
// so here the same per-bone offsets are applied every frame after Brio's own pose.

using Brio.Capabilities.Posing;
using Brio.Game.Posing.Skeletons;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;

namespace Brio.Game.Posing;

public static unsafe class ExpressionSliders
{
    public readonly record struct BoneOffset(Vector3 Position, Quaternion Rotation, Vector3 Scale);

    public sealed class Expression
    {
        public string Id = string.Empty;
        public int Priority;
        public string? Pair;
        public Dictionary<string, BoneOffset>? Transforms;
        public Dictionary<byte, Dictionary<string, BoneOffset>>? Skeletons;

        public Dictionary<string, BoneOffset>? GetOffsets(byte faceId)
        {
            if(Transforms is not null)
                return Transforms;

            if(Skeletons is null || Skeletons.Count == 0)
                return null;

            return Skeletons.TryGetValue(faceId, out var forFace) ? forFace : Skeletons.Values.First();
        }
    }

    private static readonly Dictionary<ushort, List<Expression>> _byRaceSex = [];
    private static bool _loaded;

    // Slider values per character (kept across redraws).
    private static readonly ConcurrentDictionary<SkeletonPosingCapability, ConcurrentDictionary<string, float>> _weights = new();

    // ---------- Emote expression mixer ----------
    // Scales the expression the game is playing (from an emote or Brio's expression picker), per face part.
    // 1 = as the game plays it, 0 = that part goes back to the neutral face, above 1 exaggerates it.
    // Done in each bone's local space, so e.g. lips follow the jaw even when the mouth is set to 0.

    public static readonly string[] MixParts = ["Brows", "Eyes", "Cheeks", "Mouth", "Jaw"];

    private static readonly ConcurrentDictionary<SkeletonPosingCapability, ConcurrentDictionary<string, float>> _mix = new();
    public const string MixPrefix = "Mix:";

    public static string? PartOf(string bone)
    {
        if(!bone.StartsWith("j_f_", StringComparison.Ordinal))
            return null;
        var n = bone[4..];
        if(n.Contains("lip", StringComparison.Ordinal))
            return "Mouth";
        if(n.StartsWith("ago") || n.StartsWith("dago") || n.StartsWith("haguki") || n.StartsWith("bero") || n.StartsWith("ha_"))
            return "Jaw";
        if(n.StartsWith("mab"))
            return "Eyes";
        if(n.StartsWith("mayu") || n.StartsWith("mmayu") || n.StartsWith("miken") || n.StartsWith("dmiken") || n.StartsWith("dmemoto"))
            return "Brows";
        if(n.StartsWith("hoho") || n.StartsWith("dhoho") || n.StartsWith("shoho"))
            return "Cheeks";
        return null;
    }

    public static float GetMix(SkeletonPosingCapability posing, string part)
        => _mix.TryGetValue(posing, out var m) && m.TryGetValue(part, out var v) ? v : 1f;

    public static void SetMix(SkeletonPosingCapability posing, string part, float value)
    {
        var m = _mix.GetOrAdd(posing, _ => new ConcurrentDictionary<string, float>());
        value = Math.Clamp(value, 0f, 1.5f);
        if(MathF.Abs(value - 1f) < 0.001f)
            m.TryRemove(part, out _);
        else
            m[part] = value;
        if(m.IsEmpty)
            _mix.TryRemove(posing, out _);
    }

    public static bool HasAnyMix(SkeletonPosingCapability posing) => _mix.TryGetValue(posing, out var m) && !m.IsEmpty;

    public static void ResetMix(SkeletonPosingCapability posing) => _mix.TryRemove(posing, out _);

    // ---------- Data ----------

    private static void EnsureLoaded()
    {
        if(_loaded)
            return;
        _loaded = true;

        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            foreach(var name in assembly.GetManifestResourceNames())
            {
                if(!name.Contains(".Expressions.", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    continue;

                // "...Expressions.1801_Viera_Feminine.json" (MSBuild may add a "_" before a leading digit)
                var file = name[(name.LastIndexOf(".Expressions.", StringComparison.Ordinal) + ".Expressions.".Length)..].TrimStart('_');
                if(!ushort.TryParse(file.Split('_')[0], out var raceSexId))
                    continue;

                using var stream = assembly.GetManifestResourceStream(name);
                if(stream is null)
                    continue;

                _byRaceSex[raceSexId] = Parse(stream);
            }

            Brio.Log.Info($"[Expressions] Loaded expression sliders for {_byRaceSex.Count} race/sex combinations.");
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Expressions] Couldn't load expression slider data.");
        }
    }

    private static List<Expression> Parse(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        var list = new List<Expression>();

        foreach(var item in doc.RootElement.GetProperty("Data").EnumerateArray())
        {
            var expression = new Expression
            {
                Id = item.GetProperty("Id").GetString() ?? string.Empty,
                Priority = item.TryGetProperty("Priority", out var p) ? p.GetInt32() : 0,
                Pair = item.TryGetProperty("Pair", out var pair) && pair.ValueKind == JsonValueKind.String ? pair.GetString() : null,
            };

            if(item.TryGetProperty("Transforms", out var transforms) && transforms.ValueKind == JsonValueKind.Object)
                expression.Transforms = ParseBones(transforms);

            if(item.TryGetProperty("Skeletons", out var skeletons) && skeletons.ValueKind == JsonValueKind.Object)
            {
                expression.Skeletons = [];
                foreach(var face in skeletons.EnumerateObject())
                {
                    if(byte.TryParse(face.Name, out var faceId))
                        expression.Skeletons[faceId] = ParseBones(face.Value);
                }
            }

            list.Add(expression);
        }

        // Ktisis' "LowerLipOpen" also pushes the lower lip back into the mouth (a lip bite).
        // Add a plain "LowerLipDown" that only takes its down/sideways movement, as the mirror of UpperLipOpen.
        var lower = list.FirstOrDefault(e => e.Id == "LowerLipOpen");
        if(lower is not null && list.All(e => e.Id != "LowerLipDown"))
        {
            static Dictionary<string, BoneOffset> DownOnly(Dictionary<string, BoneOffset> bones)
                => bones.ToDictionary(kv => kv.Key, kv => new BoneOffset(new Vector3(0f, kv.Value.Position.Y, kv.Value.Position.Z), Quaternion.Identity, Vector3.One));

            list.Add(new Expression
            {
                Id = "LowerLipDown",
                Priority = lower.Priority,
                Transforms = lower.Transforms is null ? null : DownOnly(lower.Transforms),
                Skeletons = lower.Skeletons?.ToDictionary(kv => kv.Key, kv => DownOnly(kv.Value)),
            });
        }

        return [.. list.OrderBy(e => e.Priority)];
    }

    private static Dictionary<string, BoneOffset> ParseBones(JsonElement bones)
    {
        var result = new Dictionary<string, BoneOffset>();
        foreach(var bone in bones.EnumerateObject())
        {
            var pos = ParseFloats(bone.Value.GetProperty("Position").GetString(), 3, 0f);
            var rot = ParseFloats(bone.Value.GetProperty("Rotation").GetString(), 4, 0f);
            var scale = ParseFloats(bone.Value.GetProperty("Scale").GetString(), 3, 1f);

            result[bone.Name] = new BoneOffset(
                new Vector3(pos[0], pos[1], pos[2]),
                Quaternion.Normalize(new Quaternion(rot[0], rot[1], rot[2], rot[3] == 0 && rot[0] == 0 && rot[1] == 0 && rot[2] == 0 ? 1 : rot[3])),
                new Vector3(scale[0], scale[1], scale[2]));
        }
        return result;
    }

    private static float[] ParseFloats(string? text, int count, float fallback)
    {
        var values = Enumerable.Repeat(fallback, count).ToArray();
        if(string.IsNullOrEmpty(text))
            return values;

        var parts = text.Split(',');
        for(int i = 0; i < count && i < parts.Length; i++)
        {
            if(float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                values[i] = v;
        }
        return values;
    }

    // ---------- Character info ----------

    /// <summary>The sliders for this character's race/sex, or null if there are none (or it isn't a normal character).</summary>
    public static IReadOnlyList<Expression>? GetExpressionsFor(Skeleton? skeleton, out byte faceId)
    {
        faceId = 0;
        if(skeleton is null || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out faceId))
            return null;

        EnsureLoaded();
        return _byRaceSex.TryGetValue(raceSexId, out var list) ? list : null;
    }

    private static bool TryGetRaceSexAndFace(Skeleton skeleton, out ushort raceSexId, out byte faceId)
    {
        raceSexId = 0;
        faceId = 0;

        var charaBase = skeleton.CharacterBase;
        if(charaBase == null)
            return false;

        var characterBase = (CharacterBase*)charaBase;
        if(characterBase->GetModelType() != CharacterBase.ModelType.Human)
            return false;

        var human = (Human*)charaBase;
        raceSexId = human->RaceSexId;
        faceId = human->Customize.Face;
        return raceSexId != 0;
    }

    /// <summary>The sliders only work with the newer (Dawntrail) faces.</summary>
    public static bool HasDawntrailFace(Skeleton? skeleton)
        => skeleton?.Partials.Any(p => p.GetBone("j_f_face") is not null) == true;

    // ---------- Weights ----------

    public static float GetWeight(SkeletonPosingCapability posing, string id)
        => _weights.TryGetValue(posing, out var w) && w.TryGetValue(id, out var v) ? v : 0f;

    public static void SetWeight(SkeletonPosingCapability posing, string id, float weight)
    {
        var w = _weights.GetOrAdd(posing, _ => new ConcurrentDictionary<string, float>());
        if(weight <= 0f)
            w.TryRemove(id, out _);
        else
            w[id] = Math.Clamp(weight, 0f, 1f);

        if(w.IsEmpty)
            _weights.TryRemove(posing, out _);
    }

    public static bool HasAny(SkeletonPosingCapability posing) => _weights.TryGetValue(posing, out var w) && !w.IsEmpty;

    public static void Reset(SkeletonPosingCapability posing) => _weights.TryRemove(posing, out _);

    public static void ResetAll()
    {
        _weights.Clear();
        _mix.Clear();
    }

    /// <summary>All non-zero slider values (and mixer values as "Mix:Part"), for saving with a scene.</summary>
    public static Dictionary<string, float>? GetAllWeights(SkeletonPosingCapability posing)
    {
        var all = _weights.TryGetValue(posing, out var w) && !w.IsEmpty ? new Dictionary<string, float>(w) : new Dictionary<string, float>();
        if(_mix.TryGetValue(posing, out var m))
            foreach(var (part, value) in m)
                all[MixPrefix + part] = value;
        return all.Count > 0 ? all : null;
    }

    public static void SetAllWeights(SkeletonPosingCapability posing, Dictionary<string, float>? weights)
    {
        Reset(posing);
        ResetMix(posing);
        if(weights is null)
            return;

        foreach(var (id, value) in weights)
        {
            if(id.StartsWith(MixPrefix, StringComparison.Ordinal))
                SetMix(posing, id[MixPrefix.Length..], value);
            else
                SetWeight(posing, id, value);
        }
    }

    // ---------- Applying ----------

    /// <summary>Runs every frame, after Brio's pose and after the face is attached to the head.</summary>
    public static void Apply(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        if(!_mix.IsEmpty && _mix.TryGetValue(posing, out var mix) && !mix.IsEmpty)
            ApplyMix(skeleton, posing, mix);

        if(_weights.IsEmpty || !_weights.TryGetValue(posing, out var weights) || weights.IsEmpty)
            return;

        try
        {
            var expressions = GetExpressionsFor(skeleton, out var faceId);
            if(expressions is null)
                return;

            // Add up every slider into one offset per bone.
            var combined = new Dictionary<string, BoneOffset>();
            foreach(var expression in expressions)
            {
                if(!weights.TryGetValue(expression.Id, out var weight) || weight <= 0f)
                    continue;

                var offsets = expression.GetOffsets(faceId);
                if(offsets is null)
                    continue;

                foreach(var (bone, target) in offsets)
                {
                    var pos = Vector3.Lerp(Vector3.Zero, target.Position, weight);
                    var rot = Quaternion.Slerp(Quaternion.Identity, target.Rotation, weight);
                    var scale = Vector3.Lerp(Vector3.One, target.Scale, weight);

                    combined[bone] = combined.TryGetValue(bone, out var prev)
                        ? new BoneOffset(prev.Position + pos, Quaternion.Normalize(prev.Rotation * rot), prev.Scale * scale)
                        : new BoneOffset(pos, rot, scale);
                }
            }

            if(combined.Count == 0)
                return;

            foreach(var partial in skeleton.Partials)
            {
                if(partial.GetBone("j_f_face") is null)
                    continue;

                var pose = partial.GetBestPose();
                if(pose == null || pose->Skeleton == null)
                    continue;

                var bones = pose->Skeleton->Bones;
                for(int i = 1; i < bones.Length; i++) // parents come before children
                {
                    var name = bones[i].Name.String;
                    if(name is null || !combined.TryGetValue(name, out var offset))
                        continue;

                    var parentIndex = pose->Skeleton->ParentIndices[i];
                    var parentRotation = Quaternion.Identity;
                    if(parentIndex >= 0)
                    {
                        var parent = pose->AccessBoneModelSpace(parentIndex, PropagateOrNot.DontPropagate);
                        parentRotation = new Quaternion(parent->Rotation.X, parent->Rotation.Y, parent->Rotation.Z, parent->Rotation.W);
                    }

                    // Same result as Ktisis: move in the parent's frame, turn and scale in the bone's own frame.
                    var model = pose->AccessBoneModelSpace(i, PropagateOrNot.Propagate);
                    var position = new Vector3(model->Translation.X, model->Translation.Y, model->Translation.Z) + Vector3.Transform(offset.Position, parentRotation);
                    var rotation = Quaternion.Normalize(new Quaternion(model->Rotation.X, model->Rotation.Y, model->Rotation.Z, model->Rotation.W) * offset.Rotation);
                    var scale = new Vector3(model->Scale.X, model->Scale.Y, model->Scale.Z) * offset.Scale;

                    model->Translation = new hkVector4f { X = position.X, Y = position.Y, Z = position.Z, W = 0 };
                    model->Rotation = new hkQuaternionf { X = rotation.X, Y = rotation.Y, Z = rotation.Z, W = rotation.W };
                    model->Scale = new hkVector4f { X = scale.X, Y = scale.Y, Z = scale.Z, W = 0 };
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Expressions] Couldn't apply expression sliders; resetting them for this character.");
            Reset(posing);
        }
    }

    private readonly record struct Qs(Vector3 T, Quaternion R, Vector3 S);

    private static Qs Read(hkQsTransformf* t)
        => new(new Vector3(t->Translation.X, t->Translation.Y, t->Translation.Z),
               new Quaternion(t->Rotation.X, t->Rotation.Y, t->Rotation.Z, t->Rotation.W),
               new Vector3(t->Scale.X, t->Scale.Y, t->Scale.Z));

    private static Qs Read(in hkQsTransformf t)
        => new(new Vector3(t.Translation.X, t.Translation.Y, t.Translation.Z),
               new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W),
               new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z));

    private static Qs Mul(Qs parent, Qs local)
        => new(parent.T + Vector3.Transform(local.T * parent.S, parent.R), Quaternion.Normalize(parent.R * local.R), parent.S * local.S);

    private static Qs Relative(Qs parent, Qs model)
    {
        var inv = Quaternion.Conjugate(parent.R);
        var s = new Vector3(parent.S.X == 0 ? 1 : parent.S.X, parent.S.Y == 0 ? 1 : parent.S.Y, parent.S.Z == 0 ? 1 : parent.S.Z);
        return new(Vector3.Transform(model.T - parent.T, inv) / s, Quaternion.Normalize(inv * model.R), model.S / s);
    }

    private static Quaternion SlerpExtra(Quaternion from, Quaternion to, float t)
    {
        if(t <= 1f)
            return Quaternion.Slerp(from, to, t);
        // Past 100%: add the extra part of the same turn again.
        var delta = Quaternion.Normalize(Quaternion.Conjugate(from) * to);
        return Quaternion.Normalize(to * Quaternion.Slerp(Quaternion.Identity, delta, t - 1f));
    }

    /// <summary>Blends face bones between the neutral face (rest pose) and what the game is playing.</summary>
    private static void ApplyMix(Skeleton skeleton, SkeletonPosingCapability posing, ConcurrentDictionary<string, float> mix)
    {
        try
        {
            foreach(var partial in skeleton.Partials)
            {
                if(partial.GetBone("j_f_face") is null)
                    continue;

                var pose = partial.GetBestPose();
                if(pose == null || pose->Skeleton == null)
                    continue;

                var sk = pose->Skeleton;
                int count = sk->Bones.Length;
                var oldModel = new Qs[count];
                var newModel = new Qs[count];
                var changed = new bool[count];

                for(int i = 0; i < count; i++)
                    oldModel[i] = Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate));

                for(int i = 0; i < count; i++) // parents come before children
                {
                    int parent = sk->ParentIndices[i];
                    var name = sk->Bones[i].Name.String;
                    float w = 1f;
                    bool mixed = name is not null && PartOf(name) is { } part && mix.TryGetValue(part, out w);
                    bool parentChanged = parent >= 0 && changed[parent];

                    if(parent < 0 || (!mixed && !parentChanged))
                    {
                        newModel[i] = oldModel[i];
                        continue;
                    }

                    var local = Relative(oldModel[parent], oldModel[i]);
                    if(mixed)
                    {
                        var rest = Read(sk->ReferencePose[i]);
                        local = new Qs(
                            Vector3.Lerp(rest.T, local.T, w),
                            SlerpExtra(rest.R, local.R, w),
                            Vector3.Lerp(rest.S, local.S, w));
                    }

                    newModel[i] = Mul(newModel[parent], local);
                    changed[i] = true;
                }

                for(int i = 0; i < count; i++)
                {
                    if(!changed[i])
                        continue;
                    var t = pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate);
                    var m = newModel[i];
                    t->Translation = new hkVector4f { X = m.T.X, Y = m.T.Y, Z = m.T.Z, W = 0 };
                    t->Rotation = new hkQuaternionf { X = m.R.X, Y = m.R.Y, Z = m.R.Z, W = m.R.W };
                    t->Scale = new hkVector4f { X = m.S.X, Y = m.S.Y, Z = m.S.Z, W = 0 };
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Expressions] Couldn't mix the emote expression; resetting the mixer for this character.");
            ResetMix(posing);
        }
    }
}
