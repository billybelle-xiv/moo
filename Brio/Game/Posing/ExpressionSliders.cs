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

    private static readonly ConcurrentDictionary<string, string?> s_partOf = new(StringComparer.Ordinal);

    /// <summary>Which part of the face a bone is in (looked up once per name).</summary>
    public static string? PartOf(string bone) => s_partOf.GetOrAdd(bone, static name => FindPart(name));

    private static string? FindPart(string bone)
    {
        if(!bone.StartsWith("j_f_", StringComparison.Ordinal))
            return null;
        var n = bone[4..];
        if(n.Contains("lip", StringComparison.Ordinal))
            return "Mouth";
        if(n.StartsWith("ago", StringComparison.Ordinal) || n.StartsWith("dago", StringComparison.Ordinal) || n.StartsWith("haguki", StringComparison.Ordinal) || n.StartsWith("bero", StringComparison.Ordinal) || n.StartsWith("ha_", StringComparison.Ordinal))
            return "Jaw";
        if(n.StartsWith("mab", StringComparison.Ordinal))
            return "Eyes";
        if(n.StartsWith("mayu", StringComparison.Ordinal) || n.StartsWith("mmayu", StringComparison.Ordinal) || n.StartsWith("miken", StringComparison.Ordinal) || n.StartsWith("dmiken", StringComparison.Ordinal) || n.StartsWith("dmemoto", StringComparison.Ordinal))
            return "Brows";
        if(n.StartsWith("hoho", StringComparison.Ordinal) || n.StartsWith("dhoho", StringComparison.Ordinal) || n.StartsWith("shoho", StringComparison.Ordinal))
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

    // "Only these bones": limits the mixer to a picked set of face bones (null = whole face).
    private static readonly ConcurrentDictionary<SkeletonPosingCapability, HashSet<string>> _mixBones = new();
    public const string MixBonePrefix = "MixBone:";

    public static IReadOnlyCollection<string>? GetMixBones(SkeletonPosingCapability posing)
        => _mixBones.TryGetValue(posing, out var b) ? b : null;

    public static void SetMixBones(SkeletonPosingCapability posing, IEnumerable<string>? bones)
    {
        var set = bones?.Where(b => b.StartsWith("j_f_", StringComparison.Ordinal)).ToHashSet();
        if(set is null || set.Count == 0)
            _mixBones.TryRemove(posing, out _);
        else
            _mixBones[posing] = set;
    }

    // ---------- Saved face sliders ("Save face as slider") ----------
    public const string SavedPrefix = "Saved:";

    private static readonly ConcurrentDictionary<SkeletonPosingCapability, string> _pendingCapture = new();
    private static List<global::Brio.Config.SavedFaceSlider>? _savedSource;
    private static int _savedVersion = -1, _savedBuiltVersion = -2;
    private static readonly Dictionary<ushort, List<Expression>> _savedByRace = [];

    private static List<global::Brio.Config.SavedFaceSlider>? SavedList => global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SavedFaceSliders;

    private static void SavedChanged()
    {
        s_changes++;
        _savedVersion++;
        global::Brio.Config.ConfigurationService.Instance?.SaveFaces();
    }

    /// <summary>Saved sliders for this character's race/sex (ids start with "Saved:").</summary>
    public static IReadOnlyList<Expression> GetSavedFor(Skeleton? skeleton)
    {
        if(skeleton is null || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out _))
            return [];

        var list = SavedList;
        if(list is null)
            return [];

        if(!ReferenceEquals(list, _savedSource) || _savedBuiltVersion != _savedVersion)
        {
            _savedSource = list;
            _savedBuiltVersion = _savedVersion;
            _savedByRace.Clear();
            foreach(var saved in list)
            {
                var bones = new Dictionary<string, BoneOffset>();
                foreach(var (bone, v) in saved.Bones)
                {
                    if(v is null || v.Length < 10)
                        continue;
                    bones[bone] = new BoneOffset(new Vector3(v[0], v[1], v[2]), Quaternion.Normalize(new Quaternion(v[3], v[4], v[5], v[6])), new Vector3(v[7], v[8], v[9]));
                }
                if(!_savedByRace.TryGetValue(saved.RaceSexId, out var forRace))
                    _savedByRace[saved.RaceSexId] = forRace = [];
                forRace.Add(new Expression { Id = SavedPrefix + saved.Name, Transforms = bones });
            }
        }

        return _savedByRace.TryGetValue(raceSexId, out var result) ? result : [];
    }

    /// <summary>Saves this character's current face (next frame) as a new slider.</summary>
    public static void RequestCapture(SkeletonPosingCapability posing, string name) => _pendingCapture[posing] = name.Trim();

    // ---------- Expression library (the game's own expressions, saved as face sliders) ----------
    private const string BaselineTag = "\u0001baseline";
    private const string LibraryTag = "\u0002";
    private static Dictionary<string, Qs>? s_baseline;   // the game's straight face, bone by bone

    /// <summary>Saves a library face (relative to the straight face recorded with RequestBaseline).</summary>
    public static void RequestLibraryCapture(SkeletonPosingCapability posing, string name) => _pendingCapture[posing] = LibraryTag + name.Trim();

    /// <summary>Records the face as it is now as the straight face library faces are measured from.</summary>
    public static void RequestBaseline(SkeletonPosingCapability posing) => _pendingCapture[posing] = BaselineTag;

    public static void ClearBaseline() => s_baseline = null;

    public static bool IsCapturePending(SkeletonPosingCapability posing) => _pendingCapture.ContainsKey(posing);

    public static int LibraryCount(Skeleton? skeleton)
    {
        var list = SavedList;
        if(list is null || skeleton is null || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out _))
            return 0;
        return list.Count(s => s.FromLibrary && s.RaceSexId == raceSexId);
    }

    /// <summary>Stopped halfway: that face doesn't count.</summary>
    public static void DropLibraryFace()
    {
        s_candidateName = null;
        s_candidateBones = null;
        s_candidateStrength = 0;
        foreach(var (who, what) in _pendingCapture)
            if(what == BaselineTag || what.StartsWith(LibraryTag, StringComparison.Ordinal))
                _pendingCapture.TryRemove(who, out _);
    }

    /// <summary>Removes the library faces for this race and gender (your own saved faces stay).</summary>
    public static void DeleteLibrary(Skeleton? skeleton, SkeletonPosingCapability posing)
    {
        var list = SavedList;
        if(list is null || skeleton is null || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out _))
            return;
        foreach(var s in list.Where(s => s.FromLibrary && s.RaceSexId == raceSexId).ToList())
        {
            SetWeight(posing, SavedPrefix + s.Name, 0f);
            list.Remove(s);
        }
        SavedChanged();
    }

    public static readonly string[] VariantParts = ["Whole face", "Brows", "Eyes", "Cheeks", "Mouth", "Jaw"];
    public static readonly string[] VariantSides = ["Both sides", "Left side", "Right side"];

    /// <summary>
    /// Makes a new face slider from part of a saved one: only one part of the face (brows,
    /// eyes, cheeks, mouth, jaw) and/or only its left or right side. Bones in the middle of
    /// the face count half on a one-sided version. Returns the new slider's name, or null.
    /// </summary>
    public static string? CreateVariant(Skeleton? skeleton, string sourceId, int part, int side)
    {
        var list = SavedList;
        if(list is null || skeleton is null || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out _))
            return null;
        var source = list.FirstOrDefault(x => x.RaceSexId == raceSexId && SavedPrefix + x.Name == sourceId);
        if(source is null || (part == 0 && side == 0))
            return null;

        string? partName = part > 0 && part < VariantParts.Length ? VariantParts[part] : null;
        var bones = new Dictionary<string, float[]>();
        foreach(var (bone, v) in source.Bones)
        {
            if(v is null || v.Length < 10)
                continue;
            if(partName is not null && PartOf(bone) != partName)
                continue;

            float k = 1f;
            bool left = bone.EndsWith("_l", StringComparison.Ordinal), right = bone.EndsWith("_r", StringComparison.Ordinal);
            if(side == 1 && right) continue;
            if(side == 2 && left) continue;
            if(side != 0 && !left && !right) k = 0.5f; // the middle of the face: half

            if(k >= 1f)
            {
                bones[bone] = (float[])v.Clone();
            }
            else
            {
                var turn = Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(new Quaternion(v[3], v[4], v[5], v[6])), k);
                bones[bone] = [v[0] * k, v[1] * k, v[2] * k, turn.X, turn.Y, turn.Z, turn.W,
                    1f + (v[7] - 1f) * k, 1f + (v[8] - 1f) * k, 1f + (v[9] - 1f) * k];
            }
        }
        if(bones.Count == 0)
            return null;

        var bits = new List<string>();
        if(partName is not null) bits.Add(partName.ToLowerInvariant());
        if(side == 1) bits.Add("left");
        if(side == 2) bits.Add("right");
        var name = $"{source.Name} ({string.Join(", ", bits)})";

        list.RemoveAll(x => x.RaceSexId == raceSexId && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        list.Add(new global::Brio.Config.SavedFaceSlider { Name = name, RaceSexId = raceSexId, Bones = bones, FromLibrary = false });
        SavedChanged();
        return name;
    }

    private static void CaptureBaseline(Skeleton skeleton)
    {
        var baseline = new Dictionary<string, Qs>();
        foreach(var partial in skeleton.Partials)
        {
            if(partial.GetBone("j_f_face") is null)
                continue;
            var pose = partial.GetBestPose();
            if(pose == null || pose->Skeleton == null)
                continue;
            var sk = pose->Skeleton;
            for(int i = 0; i < sk->Bones.Length; i++)
            {
                int parent = sk->ParentIndices[i];
                var bone = sk->Bones[i].Name.String;
                if(parent < 0 || bone is null || !bone.StartsWith("j_f_", StringComparison.Ordinal))
                    continue;
                baseline[bone] = Relative(Read(pose->AccessBoneModelSpace(parent, PropagateOrNot.DontPropagate)), Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate)));
            }
        }
        s_baseline = baseline.Count > 0 ? baseline : null;
        Brio.Log.Info($"[Expressions] Straight face recorded ({baseline.Count} bones).");
    }

    public static bool SavedNameTaken(Skeleton? skeleton, string name)
        => GetSavedFor(skeleton).Any(e => string.Equals(e.Id, SavedPrefix + name.Trim(), StringComparison.OrdinalIgnoreCase));

    public static void DeleteSaved(Skeleton? skeleton, SkeletonPosingCapability posing, string id)
    {
        var list = SavedList;
        if(list is null || skeleton is null || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out _))
            return;
        list.RemoveAll(s => s.RaceSexId == raceSexId && SavedPrefix + s.Name == id);
        SetWeight(posing, id, 0f);
        SavedChanged();
    }

    // The library keeps the strongest moment of each expression (several looks while it plays).
    private static string? s_candidateName;
    private static Dictionary<string, float[]>? s_candidateBones;
    private static float s_candidateStrength;
    private static ushort s_candidateRace;

    /// <summary>How strongly a face differs from neutral (moves in cm-ish units plus turns).</summary>
    private static float Strength(Dictionary<string, float[]> bones)
    {
        float sum = 0;
        foreach(var v in bones.Values)
        {
            sum += new Vector3(v[0], v[1], v[2]).Length() * 100f;
            sum += 2f * MathF.Acos(Math.Clamp(MathF.Abs(v[6]), 0f, 1f));
        }
        return sum;
    }

    private static readonly float[] NeutralBone = [0, 0, 0, 0, 0, 0, 1, 1, 1, 1];

    private static bool SameFace(Dictionary<string, float[]> a, Dictionary<string, float[]> b)
    {
        foreach(var bone in a.Keys.Union(b.Keys))
        {
            float[] va = a.TryGetValue(bone, out var x) ? x : NeutralBone;
            float[] vb = b.TryGetValue(bone, out var y) ? y : NeutralBone;
            if(new Vector3(va[0] - vb[0], va[1] - vb[1], va[2] - vb[2]).Length() > 0.0015f)
                return false;
            var qa = new Quaternion(va[3], va[4], va[5], va[6]);
            var qb = new Quaternion(vb[3], vb[4], vb[5], vb[6]);
            if(2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(qa), Quaternion.Normalize(qb))), 0f, 1f)) > 0.035f) // ~2 degrees
                return false;
        }
        return true;
    }

    /// <summary>Saves the strongest look of the current library expression (if it's a real, new face).</summary>
    public static string CommitLibraryFace()
    {
        var list = SavedList;
        var name = s_candidateName;
        var bones = s_candidateBones;
        var race = s_candidateRace;
        var strength = s_candidateStrength;
        s_candidateName = null; s_candidateBones = null; s_candidateStrength = 0;
        if(list is null || name is null || bones is null || bones.Count == 0)
            return "neutral";
        if(strength < 1.5f)
            return "neutral";
        foreach(var other in list.Where(x => x.FromLibrary && x.RaceSexId == race))
        {
            var ob = new Dictionary<string, float[]>();
            foreach(var (k, v) in other.Bones)
                if(v is { Length: >= 10 }) ob[k] = v;
            if(SameFace(bones, ob))
                return $"same as {other.Name}";
        }
        if(list.Any(x => x.RaceSexId == race && !x.FromLibrary && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            name += " (game)";
        list.RemoveAll(x => x.RaceSexId == race && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        list.Add(new global::Brio.Config.SavedFaceSlider { Name = name, RaceSexId = race, Bones = bones, FromLibrary = true });
        SavedChanged();
        return "saved";
    }

    private static void Capture(Skeleton skeleton, string name, bool library = false)
    {
        var list = SavedList;
        if(list is null || string.IsNullOrWhiteSpace(name) || !TryGetRaceSexAndFace(skeleton, out var raceSexId, out _))
            return;

        var bones = new Dictionary<string, float[]>();
        foreach(var partial in skeleton.Partials)
        {
            if(partial.GetBone("j_f_face") is null)
                continue;
            var pose = partial.GetBestPose();
            if(pose == null || pose->Skeleton == null)
                continue;

            var sk = pose->Skeleton;
            for(int i = 0; i < sk->Bones.Length; i++)
            {
                int parent = sk->ParentIndices[i];
                var bone = sk->Bones[i].Name.String;
                // Face bones only; the eyeballs (gaze) and the face root are left alone.
                if(parent < 0 || bone is null || !bone.StartsWith("j_f_", StringComparison.Ordinal) || bone == "j_f_face" || bone.StartsWith("j_f_eye", StringComparison.Ordinal))
                    continue;

                var local = Relative(Read(pose->AccessBoneModelSpace(parent, PropagateOrNot.DontPropagate)), Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate)));
                // Library faces are measured from the game's straight face (so 100% = exactly the
                // game's expression on a neutral face); your own from the face's rest pose.
                var rest = library && s_baseline is not null && s_baseline.TryGetValue(bone, out var straight) ? straight : Read(sk->ReferencePose[i]);
                var move = local.T - rest.T;
                var turn = Quaternion.Normalize(Quaternion.Conjugate(rest.R) * local.R);
                var scale = new Vector3(rest.S.X == 0 ? 1 : local.S.X / rest.S.X, rest.S.Y == 0 ? 1 : local.S.Y / rest.S.Y, rest.S.Z == 0 ? 1 : local.S.Z / rest.S.Z);

                bool moved = move.Length() > 1e-5f || MathF.Abs(turn.W) < 0.99999f || (scale - Vector3.One).Length() > 1e-4f;
                if(moved)
                    bones[bone] = [move.X, move.Y, move.Z, turn.X, turn.Y, turn.Z, turn.W, scale.X, scale.Y, scale.Z];
            }
        }

        if(library)
        {
            // Keep only the strongest look so far; CommitLibraryFace saves it.
            float strength = Strength(bones);
            if(s_candidateName != name || s_candidateBones is null || strength > s_candidateStrength)
            {
                s_candidateName = name;
                s_candidateBones = bones;
                s_candidateStrength = strength;
                s_candidateRace = raceSexId;
            }
            return;
        }

        if(bones.Count == 0)
        {
            Brio.Log.Info($"[Expressions] '{name}': the face is neutral, nothing to save.");
            return;
        }

        list.RemoveAll(s => s.RaceSexId == raceSexId && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        list.Add(new global::Brio.Config.SavedFaceSlider { Name = name, RaceSexId = raceSexId, Bones = bones, FromLibrary = false });
        SavedChanged();
        Brio.Log.Info($"[Expressions] Saved face slider '{name}' ({bones.Count} bones).");
    }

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

    // Goes up whenever a slider moves, so what they add up to is only worked out again then.
    private static int s_changes;
    internal sealed record SliderSum(int Changes, object? BuiltIn, object Saved, byte Face, Dictionary<string, BoneOffset> Bones);

    /// <summary>This character is gone.</summary>
    public static void Forget(SkeletonPosingCapability posing)
    {
        _weights.TryRemove(posing, out _);
        _mix.TryRemove(posing, out _);
        _mixBones.TryRemove(posing, out _);
        _pendingCapture.TryRemove(posing, out _);
        posing.SliderSum = null;
    }

    public static void SetWeight(SkeletonPosingCapability posing, string id, float weight)
    {
        var w = _weights.GetOrAdd(posing, _ => new ConcurrentDictionary<string, float>());
        if(weight <= 0f)
            w.TryRemove(id, out _);
        else
            w[id] = Math.Clamp(weight, 0f, 1f);

        if(w.IsEmpty)
            _weights.TryRemove(posing, out _);
        s_changes++; // (last, so nothing older gets remembered under the new number)
    }

    public static bool HasAny(SkeletonPosingCapability posing) => _weights.TryGetValue(posing, out var w) && !w.IsEmpty;

    public static void Reset(SkeletonPosingCapability posing)
    {
        _weights.TryRemove(posing, out _);
        s_changes++;
    }

    public static void ResetAll()
    {
        _weights.Clear();
        _mix.Clear();
        _mixBones.Clear();
        s_changes++;
    }

    /// <summary>All non-zero slider values (and mixer values as "Mix:Part"), for saving with a scene.</summary>
    public static Dictionary<string, float>? GetAllWeights(SkeletonPosingCapability posing)
    {
        var all = _weights.TryGetValue(posing, out var w) && !w.IsEmpty ? new Dictionary<string, float>(w) : new Dictionary<string, float>();
        if(_mix.TryGetValue(posing, out var m))
            foreach(var (part, value) in m)
                all[MixPrefix + part] = value;
        if(_mixBones.TryGetValue(posing, out var mb))
            foreach(var bone in mb)
                all[MixBonePrefix + bone] = 1f;
        return all.Count > 0 ? all : null;
    }

    public static void SetAllWeights(SkeletonPosingCapability posing, Dictionary<string, float>? weights)
    {
        Reset(posing);
        ResetMix(posing);
        SetMixBones(posing, null);
        if(weights is null)
            return;

        SetMixBones(posing, weights.Keys.Where(k => k.StartsWith(MixBonePrefix, StringComparison.Ordinal)).Select(k => k[MixBonePrefix.Length..]));
        foreach(var (id, value) in weights)
        {
            if(id.StartsWith(MixBonePrefix, StringComparison.Ordinal))
                continue;
            if(id.StartsWith(MixPrefix, StringComparison.Ordinal))
                SetMix(posing, id[MixPrefix.Length..], value);
            else
                SetWeight(posing, id, value);
        }
    }

    // ---------- Applying ----------

    /// <summary>Runs every frame, after Brio's pose and after the face is attached to the head.</summary>
    private static readonly ConcurrentDictionary<string, float> s_noWeights = new();

    // The eyes close from where the Blink sliders have them, so half-closed ones don't close too far.
    private static Dictionary<string, BoneOffset> WithBlink(Dictionary<string, BoneOffset> bones, IReadOnlyList<Expression> builtIn, byte faceId,
        ConcurrentDictionary<string, float> weights, float blink)
    {
        var sum = new Dictionary<string, BoneOffset>(bones);
        foreach(var expression in builtIn)
        {
            if(expression.Id is not ("BlinkL" or "BlinkR") || expression.GetOffsets(faceId) is not { } offsets)
                continue;
            float weight = blink * (1f - (weights.TryGetValue(expression.Id, out var already) ? already : 0f));
            if(weight <= 0f)
                continue;
            foreach(var (bone, target) in offsets)
            {
                var pos = target.Position * weight;
                var rot = Quaternion.Slerp(Quaternion.Identity, target.Rotation, weight);
                var scale = Vector3.Lerp(Vector3.One, target.Scale, weight);
                sum[bone] = sum.TryGetValue(bone, out var prev)
                    ? new BoneOffset(prev.Position + pos, Quaternion.Normalize(prev.Rotation * rot), prev.Scale * scale)
                    : new BoneOffset(pos, rot, scale);
            }
        }
        return sum;
    }

    /// <summary>Does this actor use the sliders or the mixer (or is a face about to be saved)?</summary>
    public static bool HasWork(SkeletonPosingCapability posing)
        => _weights.ContainsKey(posing) || _mix.ContainsKey(posing) || _pendingCapture.ContainsKey(posing);

    public static void Apply(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        // "Save face as slider": read the face as the game and Brio posed it, before the mixer and sliders.
        if(!_pendingCapture.IsEmpty && ReferenceEquals(skeleton, posing.CharacterSkeleton) && _pendingCapture.TryRemove(posing, out var captureName))
        {
            try
            {
                if(captureName == BaselineTag)
                    CaptureBaseline(skeleton);
                else if(captureName.StartsWith(LibraryTag, StringComparison.Ordinal))
                    Capture(skeleton, captureName[LibraryTag.Length..], library: true);
                else
                    Capture(skeleton, captureName);
            }
            catch(Exception ex) { Brio.Log.Warning(ex, "[Expressions] Couldn't save the face as a slider."); }
        }

        if(!_mix.IsEmpty && _mix.TryGetValue(posing, out var mix) && !mix.IsEmpty)
            ApplyMix(skeleton, posing, mix);

        float blink = Alive.Blinking(posing);
        if(!_weights.TryGetValue(posing, out var weights) || weights.IsEmpty)
        {
            if(blink <= 0f)
                return;
            weights = s_noWeights;
        }

        try
        {
            var builtIn = GetExpressionsFor(skeleton, out var faceId);
            var saved = GetSavedFor(skeleton);
            if(builtIn is null && saved.Count == 0)
                return;
            var combined = posing.SliderSum is { } sum && sum.Changes == s_changes && ReferenceEquals(sum.BuiltIn, builtIn) && ReferenceEquals(sum.Saved, saved) && sum.Face == faceId
                ? sum.Bones : null;
            if(combined is null)
            {
            IEnumerable<Expression> expressions = builtIn is null ? saved : builtIn.Concat(saved);

            // Add up every slider into one offset per bone.
            combined = [];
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

            posing.SliderSum = new SliderSum(s_changes, builtIn, saved, faceId, combined);
            }

            if(blink > 0f && builtIn is not null)
                combined = WithBlink(combined, builtIn, faceId, weights, blink);

            if(combined.Count == 0)
                return;

            // Each face bone is worked out relative to its parent (its local transform), the offset is added
            // there, and the whole face is rebuilt from the head down in one pass. Nothing depends on which
            // way the character faces or on the game carrying moves down to child bones.
            foreach(var partial in skeleton.Partials)
            {
                if(partial.GetBone("j_f_face") is null)
                    continue;

                var pose = partial.GetBestPose();
                if(pose == null || pose->Skeleton == null)
                    continue;

                var sk = pose->Skeleton;
                int count = sk->Bones.Length;
                var names = partial.BoneArray;
                var (oldModel, newModel, changed) = Room(count);

                for(int i = 0; i < count; i++)
                    oldModel[i] = Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate));

                for(int i = 0; i < count; i++) // parents come before children
                {
                    int parent = sk->ParentIndices[i];
                    var name = i < names.Length ? names[i]?.Name : null;
                    bool hasOffset = name is not null && combined.TryGetValue(name, out _);
                    bool parentChanged = parent >= 0 && changed[parent];

                    if(parent < 0 || (!hasOffset && !parentChanged))
                    {
                        newModel[i] = oldModel[i];
                        continue;
                    }

                    var local = Relative(oldModel[parent], oldModel[i]);
                    if(hasOffset)
                    {
                        var offset = combined[name!];
                        // Same as Ktisis: move in the parent's frame, turn and scale in the bone's own frame.
                        local = new Qs(local.T + offset.Position, Quaternion.Normalize(local.R * offset.Rotation), local.S * offset.Scale);
                    }

                    newModel[i] = Mul(newModel[parent], local);
                    changed[i] = true;
                }

                Write(pose, newModel, changed, count);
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

    // The same room every time (it only ever runs in the game's own update), instead of new lists every frame.
    private static Qs[] s_old = [], s_new = [];
    private static bool[] s_changed = [];

    private static (Qs[] Old, Qs[] New, bool[] Changed) Room(int count)
    {
        if(s_old.Length < count)
        {
            s_old = new Qs[count + 32];
            s_new = new Qs[count + 32];
            s_changed = new bool[count + 32];
        }
        Array.Clear(s_changed, 0, count);
        return (s_old, s_new, s_changed);
    }

    private static void Write(hkaPose* pose, Qs[] newModel, bool[] changed, int count)
    {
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
                var names = partial.BoneArray;
                var (oldModel, newModel, changed) = Room(count);
                var onlyBones = _mixBones.TryGetValue(posing, out var picked) ? picked : null;

                for(int i = 0; i < count; i++)
                    oldModel[i] = Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate));

                for(int i = 0; i < count; i++) // parents come before children
                {
                    int parent = sk->ParentIndices[i];
                    var name = i < names.Length ? names[i]?.Name : null;
                    float w = 1f;
                    bool mixed = name is not null && (onlyBones is null || onlyBones.Contains(name)) && PartOf(name) is { } part && mix.TryGetValue(part, out w);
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

                Write(pose, newModel, changed, count);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Expressions] Couldn't mix the emote expression; resetting the mixer for this character.");
            ResetMix(posing);
        }
    }
}
