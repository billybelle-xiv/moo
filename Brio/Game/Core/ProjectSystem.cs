using Brio.Capabilities.Posing;
using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Services;
using Brio.MCDF.Game.Services;
using Brio.Services.Models;
using Brio.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;
using MessagePack;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.Game.Core;

[MessagePackObject]
public class BrioProjects
{
    [Key(0)] public List<Project> Projects { get; set; } = [];
}

[MessagePackObject]
public record class Project
{
    [Key(0)] public int Version { get; set; } = 2;

    [Key(1)] public required string Name { get; set; }
    [Key(2)] public string? Description { get; set; }

    [Key(3)] public required string Path { get; set; }
    [Key(4)] public string? ImagePath { get; set; }

    [Key(5)] public DateTime? Created { get; set; }
    [Key(6)] public DateTime? LastModified { get; set; }

    // Where the project was saved, e.g. "Kugane, Hingashi". Empty if unknown.
    [Key(7)] public string? Location { get; set; }
}

public class ProjectSystem : IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly SceneService _sceneService;
    private readonly IClientState _clientState;
    private readonly IDataManager _dataManager;
    private readonly ITextureProvider _textureProvider;
    private readonly ITextureReadbackProvider _textureReadback;
    private readonly VirtualCameraManager _cameraManager;
    private readonly ConfigurationService _configurationService;
    private readonly EntityManager _entityManager;

    // Longest side of a project preview picture, in pixels.
    private const int PreviewMaxSize = 640;
    private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private static readonly Guid PngContainerGuid = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");

    private bool _isCapturingPreview;
    public bool IsCapturingPreview => _isCapturingPreview;

    public bool IsLoading => _sceneService.IsLoading;

    public bool IsEnabled = true;

    private string ProjectSaveFolder => Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "Data", "Projects");
    private string BrioDataPath => Path.Combine(ProjectSaveFolder, "brio.data");
    private string PreviewFolder => Path.Combine(ProjectSaveFolder, "Previews");

    public BrioProjects BrioProjects { get; set; } = new BrioProjects();

    public Project? CurrentProject { get; private set; }

    public ProjectSystem(IDalamudPluginInterface pluginInterface, IFramework framework, SceneService sceneService, GPoseService gPoseService,
        IClientState clientState, IDataManager dataManager, ITextureProvider textureProvider, ITextureReadbackProvider textureReadback,
        VirtualCameraManager cameraManager, ConfigurationService configurationService, EntityManager entityManager)
    {
        _entityManager = entityManager;
        _pluginInterface = pluginInterface;
        _framework = framework;
        _gPoseService = gPoseService;
        _sceneService = sceneService;
        _clientState = clientState;
        _dataManager = dataManager;
        _textureProvider = textureProvider;
        _textureReadback = textureReadback;
        _cameraManager = cameraManager;
        _configurationService = configurationService;

        Directory.CreateDirectory(ProjectSaveFolder);

        LoadProjectData();
        try
        {
            FillInMissingLocations();
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Couldn't look up where the projects were saved.");
        }

        gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        sceneService.Cleared += CloseProject;
    }


    // Saving while a scene is still coming in would keep only the half that's there already.
    private volatile bool _saving;
    private int _sceneGeneration;

    private bool StillLoading()
    {
        if(_saving)
        {
            Brio.NotifyError("A project save is still finishing.");
            return true;
        }
        if(!_sceneService.IsLoading)
            return false;
        Brio.PopToast("The scene is still loading. Give it a moment, then save again.", "BillyBrio", Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
        return true;
    }

    public async void NewProject(string projectName, string? Description)
    {
        if(StillLoading())
            return;
        if(global::Brio.Core.BeforeView.EndAll())
        {
            _ = _framework.RunOnTick(() => NewProject(projectName, Description), delayTicks: 4);
            return;
        }

        var name = SafeFile.Name(projectName, "Project");
        var folder = Path.Combine(ProjectSaveFolder, $"{name}-{DateTime.Now:yyyy-MM-dd-HH-mm-ss-fffffff}");
        var path = Path.Combine(folder, name + ".brioproj");
        _saving = true;

        try
        {
            var scene = _sceneService.CaptureScene();

            Brio.Log.Verbose($"saving new project: {path}");

            _sceneService.WarnIfSkipped();
            var project = new Project { Name = projectName, Path = path, Description = Description, Created = DateTime.UtcNow, Location = GetLocationName(scene.Manifest.MetaData?.Territory ?? 0) };
            var open = CurrentProject;
            var generation = _sceneGeneration;
            await SceneFiles.SaveAsync(_sceneService, scene, path).ConfigureAwait(false);
            await _framework.RunOnFrameworkThread(() =>
            {
                BrioProjects.Projects.Add(project);
                SaveProjectData();
                if(generation == _sceneGeneration && _gPoseService.IsGPosing && ReferenceEquals(open, CurrentProject))
                {
                    CurrentProject = project;
                    TakePreviewPicture(project);
                }
            });
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception while saving a new project.");
            Brio.NotifyError($"\"{projectName}\" was NOT saved: {ex.Message}");
        }
        finally { _saving = false; }
    }

    public async void SaveProject(Project project)
    {
        if(StillLoading())
            return;
        if(global::Brio.Core.BeforeView.EndAll())
        {
            _ = _framework.RunOnTick(() => SaveProject(project), delayTicks: 4);
            return;
        }

        _saving = true;
        try
        {
            var scene = _sceneService.CaptureScene();
            var location = GetLocationName(scene.Manifest.MetaData?.Territory ?? 0);
            var old = project.Path;
            var migrate = Path.GetDirectoryName(old) == ProjectSaveFolder;
            var path = migrate ? Path.Combine(ProjectSaveFolder, Path.GetFileNameWithoutExtension(old), Path.GetFileName(old)) : old;
            _sceneService.WarnIfSkipped();
            await SceneFiles.SaveAsync(_sceneService, scene, path, keepOld: true).ConfigureAwait(false);
            await _framework.RunOnFrameworkThread(() =>
            {
                project.Path = path;
                project.LastModified = DateTime.UtcNow;
                project.Location = location;
                SaveProjectData();
                if(migrate && File.Exists(old)) File.Move(old, path + ".bak", true);
                if(ReferenceEquals(project, CurrentProject)) TakePreviewPicture(project);
            });
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception while saving a project.");
            Brio.NotifyError($"\"{project.Name}\" was NOT saved: {ex.Message}");
        }
        finally { _saving = false; }
    }

    public void ClearScene() => _sceneService.ClearScene();

    /// <summary>What's in GPose now isn't the project that was open, so Save mustn't write over it.</summary>
    public void CloseProject()
    {
        _sceneGeneration++;
        CurrentProject = null;
    }

    public void LoadProject(Project project, bool destroyAll, bool useRelativeLightPositions = true, bool useRelativeWorldObjectPositions = true, SceneImportOptions importOptions = SceneImportOptions.All)
    {
        try
        {
            var result = _sceneService.Deserialize(File.ReadAllBytes(project.Path));
            SceneFiles.Resolve(result, project.Path);
            // Not loaded: Save still belongs to the project that's open.
            // Only its lights or cameras added to what you have: that isn't this project either.
            if(_sceneService.ImportScene(result, destroyAll, useRelativeLightPositions, useRelativeWorldObjectPositions, importOptions)
                && importOptions.HasFlag(SceneImportOptions.Actors))
                CurrentProject = project;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception while loading a project.");
            Brio.NotifyError(File.Exists(project.Path)
                ? $"\"{project.Name}\" couldn't be loaded. An auto-save may still have it."
                : $"The file of \"{project.Name}\" is gone, so it can't be loaded.");
        }
    }

    public void DeleteProject(Project project)
    {
        try
        {
            if(_saving) { Brio.NotifyError("Wait for the project save to finish before deleting."); return; }
            // Already gone (deleted by hand): it still has to leave the list.
            if(File.Exists(project.Path))
                File.Delete(project.Path);
            if(File.Exists(project.Path + ".bak"))
                File.Delete(project.Path + ".bak");

            if(CurrentProject is not null && CurrentProject.Equals(project))
                CurrentProject = null;

            var folder = Path.GetDirectoryName(project.Path);
            if(folder != null && Path.GetDirectoryName(folder) == ProjectSaveFolder && Directory.Exists(folder))
                SceneFiles.RemoveFolder(folder, auto: false);
            BrioProjects.Projects.Remove(project);
            DeletePreviewFile(project.ImagePath);
            SaveProjectData();
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception while deleting a project.");
            Brio.NotifyError($"\"{project.Name}\" couldn't be deleted: {ex.Message}");
        }
    }

    // ---------- Location ----------

    /// <summary>"Kugane, Hingashi" style name for a zone, or "" if unknown.</summary>
    public string GetLocationName(uint territory)
    {
        if(territory == 0)
            return string.Empty;

        try
        {
            if(!_dataManager.GetExcelSheet<TerritoryType>().TryGetRow(territory, out var tt))
                return string.Empty;

            var place = tt.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
            var region = tt.PlaceNameZone.ValueNullable?.Name.ExtractText() ?? string.Empty;

            if(string.IsNullOrWhiteSpace(place))
                return region;

            if(string.IsNullOrWhiteSpace(region) || region == place)
                return place;

            return $"{place}, {region}";
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"Couldn't look up the name of zone {territory}.");
            return string.Empty;
        }
    }

    // Projects saved before locations were added: read the zone out of the save file once.
    private void FillInMissingLocations()
    {
        bool changed = false;

        foreach(var project in BrioProjects.Projects)
        {
            if(project.Location is not null)
                continue;

            try
            {
                if(File.Exists(project.Path))
                {
                    var scene = _sceneService.Deserialize(File.ReadAllBytes(project.Path));
                    project.Location = GetLocationName(scene.Manifest.MetaData?.Territory ?? 0);
                }
                else
                {
                    project.Location = string.Empty;
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, $"Couldn't read the location of project {project.Name}.");
                project.Location = string.Empty;
            }

            changed = true;
        }

        if(changed)
            SaveProjectData();
    }

    // ---------- Preview picture ----------

    /// <summary>
    /// Takes a picture through the preview camera (or the camera you're looking
    /// through, if none is picked) and saves it as the project's preview.
    /// Brio's windows aren't in the picture.
    /// </summary>
    private void TakePreviewPicture(Project project)
    {
        if(_isCapturingPreview || !_gPoseService.IsGPosing)
            return;

        uint viewportId;
        try
        {
            viewportId = ImGui.GetMainViewport().ID;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Couldn't find the game screen for the project preview.");
            return;
        }

        _isCapturingPreview = true;
        _ = _framework.RunOnTick(() => CapturePreviewAsync(project, viewportId));
    }

    private async Task CapturePreviewAsync(Project project, uint viewportId)
    {
        var originalCamera = _cameraManager.CurrentCamera;
        var previewCamera = _cameraManager.GetPreviewCamera();
        bool switched = false;

        try
        {
            // No preview camera picked (or forgotten): look through every camera and use the
            // one with the best view of the people in the scene.
            bool looked = false;
            if(previewCamera is null)
            {
                try
                {
                    previewCamera = await PickBestPreviewCameraAsync(originalCamera);
                    looked = previewCamera is not null;
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "[Preview] Couldn't pick the best camera; using the current one.");
                    previewCamera = null;
                }
                if(_cameraManager.CurrentCamera != originalCamera)
                {
                    if(previewCamera is null)
                    {
                        // Nothing better found: back to the camera you were using for the shot.
                        RestoreCamera(originalCamera);
                        await _framework.DelayTicks(5);
                    }
                    else
                    {
                        switched = true; // looking around moved the view: put it back afterwards
                    }
                }
            }

            if(previewCamera is not null && (previewCamera != originalCamera || looked))
            {
                if(_cameraManager.CurrentCamera != previewCamera)
                    _cameraManager.SelectCamera(previewCamera);
                switched = true;

                // Let the game draw a few frames through the new camera.
                await _framework.DelayTicks(5);
            }

            var shotCamera = previewCamera ?? originalCamera;
            var posing = _configurationService.Configuration.Posing;
            bool portrait = posing.VerticalPreviewCompat && shotCamera?.IsPortraitMode == true;

            using var screen = await _textureProvider.CreateFromImGuiViewportAsync(new ImGuiViewportTextureArgs
            {
                ViewportId = viewportId,
                TakeBeforeImGuiRender = true,
            }, "Brio project preview");

            if(switched)
            {
                RestoreCamera(originalCamera);
                switched = false;
            }

            var uv0 = Vector2.Zero;
            var uv1 = Vector2.One;
            float rotation = 0;

            if(portrait)
            {
                switch(posing.VerticalPreviewThumbnailMode)
                {
                    case 0:
                        rotation = VerticalPreviewMapping.AngleRadiansFor(posing);
                        break;
                    case 1:
                        (uv0, uv1) = VerticalPreviewMapping.PreviewAreaUv(new Vector2(screen.Width, screen.Height), posing);
                        break;
                }
            }

            float cropW = screen.Width * (uv1.X - uv0.X);
            float cropH = screen.Height * (uv1.Y - uv0.Y);
            float scale = MathF.Min(1f, PreviewMaxSize / MathF.Max(1f, MathF.Max(cropW, cropH)));
            int width = Math.Max(1, (int)(cropW * scale));
            int height = Math.Max(1, (int)(cropH * scale));

            var (spec, data) = await _textureReadback.GetRawImageAsync(screen, new TextureModificationArgs
            {
                Uv0 = uv0,
                Uv1 = uv1,
                NewWidth = width,
                NewHeight = height,
                MakeOpaque = true,
                DxgiFormat = DXGI_FORMAT_B8G8R8A8_UNORM,
            }, leaveWrapOpen: true);

            var pixels = RotatePixels(data, spec.Width, spec.Height, spec.Pitch, rotation, out int outW, out int outH);

            Directory.CreateDirectory(PreviewFolder);
            var path = Path.Combine(PreviewFolder, $"{Guid.NewGuid():N}.png");

            using(var picture = _textureProvider.CreateFromRaw(RawImageSpecification.Bgra32(outW, outH), pixels, "Brio project preview (final)"))
            {
                await _textureReadback.SaveToFileAsync(picture, PngContainerGuid, path, leaveWrapOpen: true);
            }

            await _framework.RunOnFrameworkThread(() =>
            {
                var old = project.ImagePath;
                project.ImagePath = path;
                SaveProjectData();

                if(old != path)
                    DeletePreviewFile(old);
            });

            Brio.Log.Info($"[Preview] Saved preview picture for project '{project.Name}' ({outW}x{outH}).");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[Preview] Couldn't take the preview picture for project '{project.Name}'.");
        }
        finally
        {
            if(switched)
                await _framework.RunOnFrameworkThread(() => RestoreCamera(originalCamera));

            _isCapturingPreview = false;
        }
    }

    // ---------- Automatic preview camera ----------

    private readonly record struct FocusActor(Vector3 Head, Vector3 Waist, Vector3 Feet, Vector3 Forward, float Weight);

    /// <summary>
    /// Looks through each camera for a few frames and scores how well it shows the people in
    /// the scene (the selected actor counts most). Returns null when there's nothing to choose.
    /// Leaves whichever camera was looked at last selected.
    /// </summary>
    private async Task<VirtualCamera?> PickBestPreviewCameraAsync(VirtualCamera? originalCamera)
    {
        var cameras = _cameraManager.GetAllCameras().Select(c => c.VirtualCamera).Distinct().ToList();
        if(_cameraManager.GetDefaultCamera()?.VirtualCamera is { } standard && !cameras.Contains(standard))
            cameras.Add(standard);
        if(cameras.Count < 2)
            return null;

        var focus = GatherFocus();
        if(focus.Count == 0)
            return null;

        // The current camera first: no switch needed for it.
        if(originalCamera is not null && cameras.Remove(originalCamera))
            cameras.Insert(0, originalCamera);

        VirtualCamera? best = null;
        float bestScore = 0;
        foreach(var camera in cameras)
        {
            if(_cameraManager.CurrentCamera != camera)
            {
                _cameraManager.SelectCamera(camera);
                await _framework.DelayTicks(4);
            }
            float score = ScoreView(focus, camera);
            Brio.Log.Debug($"[Preview] Camera {camera.CameraID}: score {score:0.000}");
            if(score > bestScore)
            {
                bestScore = score;
                best = camera;
            }
        }
        Brio.Log.Info($"[Preview] No preview camera picked: using camera {best?.CameraID.ToString() ?? "(current)"} (score {bestScore:0.000}).");
        return best;
    }

    private unsafe List<FocusActor> GatherFocus()
    {
        var list = new List<FocusActor>();
        var selected = _entityManager.SelectedEntity as ActorEntity;
        foreach(var actor in _entityManager.TryGetAllActors())
        {
            try
            {
                if(!actor.TryGetCapability<PosingCapability>(out var posing))
                    continue;
                var skeleton = posing.SkeletonPosing.CharacterSkeleton;
                if(skeleton is null || !skeleton.IsValid)
                    continue;
                var charaBase = skeleton.CharacterBase;
                if(charaBase == null || !charaBase->CharacterBase.DrawObject.IsVisible)
                    continue;

                var root = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position;
                var rotation = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation;
                var model = new Transform
                {
                    Position = root,
                    Rotation = rotation,
                    Scale = (Vector3)charaBase->CharacterBase.DrawObject.Object.Scale * charaBase->ScaleFactor,
                }.ToMatrix();

                var headBone = skeleton.GetFirstVisibleBone("j_kao");
                var waistBone = skeleton.GetFirstVisibleBone("j_kosi");
                var head = headBone is null ? root + new Vector3(0, 1.6f, 0) : Vector3.Transform(headBone.LastTransform.Position, model);
                var waist = waistBone is null ? root + new Vector3(0, 0.9f, 0) : Vector3.Transform(waistBone.LastTransform.Position, model);
                var forward = Vector3.Transform(Vector3.UnitZ, rotation);

                list.Add(new FocusActor(head, waist, root, forward, actor == selected ? 3f : 1f));
            }
            catch(Exception ex)
            {
                Brio.Log.Debug(ex, "[Preview] Skipped an actor while picking the camera.");
            }
        }
        return list;
    }

    private unsafe float ScoreView(List<FocusActor> focus, VirtualCamera camera)
    {
        var brioCamera = camera.BrioCamera;
        var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if(brioCamera == null || device == null || device->Width == 0 || device->Height == 0)
            return 0;
        var screen = new Vector2(device->Width, device->Height);
        var cameraPos = camera.ViewPosition;

        bool OnScreen(Vector2 p, float margin) =>
            p.X >= screen.X * margin && p.X <= screen.X * (1 - margin) && p.Y >= screen.Y * margin && p.Y <= screen.Y * (1 - margin);

        float total = 0, weights = 0;
        var center = Vector2.Zero;
        float centerWeights = 0;
        foreach(var f in focus)
        {
            weights += f.Weight;
            if(!brioCamera->WorldToScreen(f.Head, out var head) || !OnScreen(head, 0.02f))
                continue; // no face in the picture: this person scores nothing

            float s = 0.35f;
            bool waistOk = brioCamera->WorldToScreen(f.Waist, out var waist) && OnScreen(waist, 0f);
            bool feetOk = brioCamera->WorldToScreen(f.Feet, out var feet) && OnScreen(feet, 0f);
            if(waistOk) s += 0.15f;
            if(feetOk) s += 0.05f;

            // Size: head to waist taking roughly 15-50% of the picture height is a nice framing.
            if(waistOk)
            {
                float span = MathF.Abs(waist.Y - head.Y) / screen.Y;
                float size = span < 0.15f ? span / 0.15f : span > 0.5f ? MathF.Max(0f, 1f - (span - 0.5f) / 0.5f) : 1f;
                s += 0.2f * size;
            }

            // Facing the camera (front or three-quarter view) beats their back.
            var toCamera = cameraPos - f.Head;
            toCamera.Y = 0;
            var forward = f.Forward;
            forward.Y = 0;
            if(toCamera.LengthSquared() > 1e-4f && forward.LengthSquared() > 1e-4f)
            {
                float facing = Vector3.Dot(Vector3.Normalize(toCamera), Vector3.Normalize(forward));
                s += 0.25f * Math.Clamp((facing + 0.3f) / 1.3f, 0f, 1f);
            }

            total += s * f.Weight;
            var mid = waistOk ? (head + waist) * 0.5f : head;
            center += mid * f.Weight;
            centerWeights += f.Weight;
        }

        if(weights <= 0 || centerWeights <= 0)
            return 0;

        // The people as a whole roughly in the middle of the picture.
        center /= centerWeights;
        var off = (center - screen * 0.5f) / (screen * 0.5f);
        float centered = 1f - 0.25f * Math.Clamp(off.Length(), 0f, 1.5f);

        return total / weights * centered;
    }

    private void RestoreCamera(VirtualCamera? camera)
    {
        var target = camera ?? _cameraManager.GetDefaultCamera()?.VirtualCamera;
        if(target is not null && _cameraManager.CurrentCamera != target)
            _cameraManager.SelectCamera(target);
    }

    /// <summary>
    /// Copies the picture into a tightly packed BGRA buffer, turning it by
    /// <paramref name="angle"/> the same way the Vertical Previewer shader does.
    /// </summary>
    private static byte[] RotatePixels(byte[] src, int width, int height, int pitch, float angle, out int outWidth, out int outHeight)
    {
        if(pitch <= 0)
            pitch = width * 4;

        float c = MathF.Round(MathF.Cos(angle));
        float s = MathF.Round(MathF.Sin(angle));
        bool swap = MathF.Abs(s) > 0.5f;

        outWidth = swap ? height : width;
        outHeight = swap ? width : height;

        var dst = new byte[outWidth * outHeight * 4];
        float halfW = width / 2f, halfH = height / 2f;
        float halfOutW = outWidth / 2f, halfOutH = outHeight / 2f;

        for(int oy = 0; oy < outHeight; oy++)
        {
            float v = oy + 0.5f - halfOutH;
            for(int ox = 0; ox < outWidth; ox++)
            {
                float u = ox + 0.5f - halfOutW;

                // Same rotation as the shader: game = center + R(display - center)
                int sx = Math.Clamp((int)MathF.Floor(halfW + u * c + v * s), 0, width - 1);
                int sy = Math.Clamp((int)MathF.Floor(halfH - u * s + v * c), 0, height - 1);

                Buffer.BlockCopy(src, sy * pitch + sx * 4, dst, (oy * outWidth + ox) * 4, 4);
            }
        }

        return dst;
    }

    private void DeletePreviewFile(string? path)
    {
        if(string.IsNullOrEmpty(path))
            return;

        try
        {
            // Only ever delete our own preview pictures.
            if(File.Exists(path) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(PreviewFolder), StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"Couldn't delete old preview picture {path}.");
        }
    }

    private void LoadProjectData()
    {
        // The list is a small file of its own. If it got damaged, the one before it, or the project files
        // themselves, bring the projects back. (It used to keep all of BillyBrio from starting.)
        bool valid = TryReadList(BrioDataPath, out var list);
        if(valid) BrioProjects = list;
        bool damaged = !valid && File.Exists(BrioDataPath);
        if(!valid)
            BrioProjects = TryReadList(BrioDataPath + ".bak", out var before) ? before : new BrioProjects();
        try
        {
            int found = 0;
            var indexed = BrioProjects.Projects.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var file in Directory.EnumerateFiles(ProjectSaveFolder, "*.brioproj")
                .Concat(Directory.EnumerateDirectories(ProjectSaveFolder).SelectMany(d => Directory.EnumerateFiles(d, "*.brioproj"))).Order())
            {
                if(!indexed.Add(file))
                    continue;
                // "My project-2026-12-25-11-02-33" was called "My project".
                var name = Path.GetFileNameWithoutExtension(file);
                if(Path.GetDirectoryName(file) == ProjectSaveFolder)
                    name = System.Text.RegularExpressions.Regex.Replace(name, @"-\d{4}(-\d\d){5}$", "");
                BrioProjects.Projects.Add(new Project { Name = name.Length > 0 ? name : "Project", Path = file, Created = File.GetCreationTimeUtc(file) });
                found++;
            }
            if((valid && found == 0) || (!damaged && BrioProjects.Projects.Count == 0))
                return; // simply nothing saved yet
            if(damaged)
                File.Copy(BrioDataPath, BrioDataPath + ".damaged", true);
            SafeFile.Write(BrioDataPath, MessagePackSerializer.Serialize(BrioProjects), keepOld: valid);
            Brio.Log.Warning($"Recovered the project list: {BrioProjects.Projects.Count} project(s), {found} of them from their own files.");
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't make the project list again.");
        }
    }

    private static bool TryReadList(string path, out BrioProjects list)
    {
        list = new BrioProjects();
        try
        {
            if(!File.Exists(path) || MessagePackSerializer.Deserialize<BrioProjects>(File.ReadAllBytes(path)) is not { Projects: not null } read)
                return false;
            list = read;
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Couldn't read the project list.");
            return false;
        }
    }

    private void SaveProjectData()
    {
        byte[] bytes = MessagePackSerializer.Serialize(BrioProjects);

        SafeFile.Write(BrioDataPath, bytes, keepOld: true);
    }

    public void DeleteAllProjects()
    {
        foreach(var project in BrioProjects.Projects.ToArray())
            DeleteProject(project);
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(!newState)
            CloseProject(); // the scene is gone; next time starts empty
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        _sceneService.Cleared -= CloseProject;
    }
}
