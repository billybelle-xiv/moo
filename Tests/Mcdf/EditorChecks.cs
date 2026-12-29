using Brio.Game.Cutscene;
using System.Diagnostics;
using Brio.Core;
using Brio.Game.Core;
using Brio.Services.Timeline;
using Brio.Library.Sources;
using Brio.Resources;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class EditorChecks
{
    public static void Run(string root)
    {
        foreach(float pitch in new[] { -90f, 90f, -23f })
        {
            var q = new Vector3(pitch, 58f, 19f).ToQuaternion();
            if(Math.Abs(Quaternion.Dot(q, q.ToEuler().ToQuaternion())) < 0.999999f)
                throw new Exception("Euler conversion lost orientation");
            var matrix = Matrix4x4.CreateScale(-1, 2, 3) * Matrix4x4.CreateFromQuaternion(q)
                * Matrix4x4.CreateTranslation(1, 2, 3);
            var restored = matrix.ToTransform().ToMatrix();
            foreach(var p in new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
                if(Vector3.Distance(Vector3.Transform(p, matrix), Vector3.Transform(p, restored)) > 0.00001f)
                    throw new Exception("Lost reflected axis");
        }

        var moving = new TrackKeyframe(7, new Transform { Position = Vector3.One }) { Components = TransformComponents.Position };
        moving.MergeMissing(new TrackKeyframe(7, new Transform { Scale = Vector3.One, Rotation = Quaternion.Identity }));
        if(moving.Components != TransformComponents.All || moving.Transform.Position != Vector3.One ||
            moving.Transform.Scale != Vector3.One || moving.Transform.Rotation != Quaternion.Identity)
            throw new Exception("Lost transform channels on drop");
        var camera = new TrackKeyframe(7, default) { Camera = new() { Zoom = 7 }, CameraComponents = CameraComponents.Lens };
        camera.MergeMissing(new TrackKeyframe(7, default) { Camera = new() { Position = Vector3.One, Zoom = 3 } });
        if(camera.CameraComponents != CameraComponents.All || camera.Camera?.Position != Vector3.One || camera.Camera?.Zoom != 7)
            throw new Exception("Lost camera channels on drop");

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Reserve(string name) => (string)typeof(AutoSaveService)
            .GetMethod("UniquePoseName", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [taken, name])!;
        if(Reserve("Alice-Companion") != "Alice-Companion.pose" || Reserve("alice-companion") != "alice-companion (2).pose")
            throw new Exception("Companion pose name collision");

        Animation(root);
        Camera(root);
        Library(root);
        Console.WriteLine("PASS PAP bounds, looping camera, Euler poles, reflected transforms, channel collisions, pose names and library edits");
    }

    private static void Animation(string root)
    {
        var method = typeof(Brio.MCDF.Game.Services.MCDFService)
            .GetMethod("ReadHavokData", BindingFlags.Static | BindingFlags.NonPublic)!;
        var path = Path.Combine(root, "test.pap");
        byte[]? Read(int length, int start, int end)
        {
            var bytes = new byte[64];
            BitConverter.GetBytes(start).CopyTo(bytes, 18);
            BitConverter.GetBytes(end).CopyTo(bytes, 22);
            File.WriteAllBytes(path, bytes[..length]);
            return (byte[]?)method.Invoke(null, [path]);
        }
        if(Read(8, 26, 64) != null || Read(60, 26, 64) != null || Read(64, 25, 64) != null ||
            Read(64, 40, 30) != null || Read(64, 26, 64)?.Length != 38)
            throw new Exception("Incorrect PAP section bounds");
    }

    private static void Camera(string root)
    {
        var type = typeof(CutsceneManager);
        var manager = (CutsceneManager)RuntimeHelpers.GetUninitializedObject(type);
        var timer = new Stopwatch();
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        type.GetField("Stopwatch", hidden)!.SetValue(manager, timer);
        type.GetField("<CameraSettings>k__BackingField", hidden)!.SetValue(manager, new CutsceneCameraSettings { Loop = true });
        type.GetProperty("BaseRotation", hidden)!.SetValue(manager, Quaternion.Identity);
        var path = Path.Combine(root, "test.xcp");
        using(var writer = new BinaryWriter(File.Create(path)))
        {
            writer.Write("XCP1"u8);
            writer.Write(3);
            for(int i = 0; i < 3; i++)
                foreach(float value in new float[] { i, 0, 0, 0, 0, 0, 1, 0.7f })
                    writer.Write(value);
        }
        if(!manager.TryLoadPath(path) || manager.LoadedPath != path) throw new Exception("Camera load failed");
        timer.Start();
        Thread.Sleep(90);
        if(manager.UpdateCamera() == null || timer.ElapsedMilliseconds < 80 || manager.PlaybackFov != 0.7f)
            throw new Exception("Camera loop reset playback time or lost FOV");
        timer.Stop();
    }

    private static void Library(string root)
    {
        var provider = (ResourceProvider)RuntimeHelpers.GetUninitializedObject(typeof(ResourceProvider));
        typeof(ResourceProvider).GetProperty("Instance")!.SetValue(null, provider);
        var path = Path.Combine(root, new string('a', 61) + "suffix.chara");
        File.WriteAllText(path, """{"Author":"artist","Tags":["original"],"Base64Image":"invalid!"}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var source = new FileSource(null!, "test", root);
        var info = (Brio.Files.AnamnesisCharaFileInfo)RuntimeHelpers.GetUninitializedObject(typeof(Brio.Files.AnamnesisCharaFileInfo));
        var entry = new FileEntry(source, path, info);
        if(!entry.Search(["suffix"])) throw new Exception("Truncated search");
        var previous = entry.Changed;
        typeof(FileEntry).GetMethod("RenameTag", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(entry, ["original", "replacement"]);
        var data = (Brio.Files.AnamnesisCharaFile)entry.Load()!;
        if(entry.Changed <= previous || data.Tags?.Single().Name != "replacement" || data.Base64Image != "invalid!")
            throw new Exception("Library rename lost metadata or left stale timestamp");
        if(!entry.SaveMetadata("artist", "2", "updated", "replacement", data.Base64Image))
            throw new Exception("Saving metadata failed");
        var saved = (Brio.Files.AnamnesisCharaFile)entry.Load()!;
        if(saved.Tags?.Count != 1 || entry.Tags.Count <= 1 || saved.Base64Image != "invalid!" ||
            saved.Description != "updated" || entry.Version != "2")
            throw new Exception("Generated tags, preview or metadata incorrect");
    }
}
