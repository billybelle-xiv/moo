using Brio.Config;
using Brio.Core;
using Brio.Entities.Core;
using Brio.Game.Input;
using Brio.Services;
using Brio.UI.Widgets.World.Lights;
using Brio.UI.Windows.Specialized;
using System.Numerics;

using StructsQuaternion = FFXIVClientStructs.FFXIV.Common.Math.Quaternion;
using StructsTransforms = FFXIVClientStructs.FFXIV.Client.Graphics.Transform;
using StructsVector3 = FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace Brio.Capabilities.World;

public class LightTransformCapability : LightCapability, ITransformable, IHistoryCompatible
{
    public bool OverlayOpen
    {
        get => _overlayWindow.IsOpen;
        set
        {
            _overlayWindow.IsOpen = value;
            if(value == false)
                _gameInputService.AllowEscape = true;
        }
    }
    public bool IsGismoVisible
    {
        get => GameLight.IsGismoVisible;
        set => GameLight.IsGismoVisible = value;
    }
    public bool IsAdvancedGismoVisible
    {
        get => GameLight.IsAdvancedGismoVisible;
        set => GameLight.IsAdvancedGismoVisible = value;
    }

    // Is it somewhere else than where it started?
    public bool HasOverride
    {
        get
        {
            var now = Transform;
            return Vector3.DistanceSquared(now.Position, GameLight.SpawnPosition) > 1e-8f
                || Vector3.DistanceSquared(now.Scale, GameLight.SpawnScale) > 1e-8f
                || System.MathF.Abs(System.Numerics.Quaternion.Dot(now.Rotation, GameLight.SpawnRotation)) < 0.99999f;
        }
    }

    public bool CanUndo
        => Entity.EntityManager.CanUndoSelected;
    public bool CanRedo
        => Entity.EntityManager.CanRedoSelected;

    private readonly PosingOverlayWindow _overlayWindow;
    private readonly GameInputService _gameInputService;
    private readonly ConfigurationService _configurationService;
    private readonly HistoryService _historyService;
    private readonly LightWindow _lightWindow;

    public bool LightWindowOpen
    {
        get => _lightWindow.IsOpen;
        set => _lightWindow.IsOpen = value;
    }

    public bool IsTransformDraggingActive = false;

    public bool IsTransformFrozen { get; set; }
    public bool TransformOverride => rotation != Vector3.Zero || position != Vector3.Zero || scale != Vector3.Zero;

    public Transform Transform
    {
        get
        {
            _originalTransform ??= field;
            return field;
        }
        set
        {
            _originalTransform ??= field;
            StructsTransform = new StructsTransforms()
            {
                Position = value.Position,
                Rotation = Quaternion.Multiply(Quaternion.CreateFromYawPitchRoll(rotation.Y, rotation.X, rotation.Z), Transform.Rotation),
                Scale = value.Scale
            };

            SetTransform(value);

            field = value;
        }
    }

    public Transform OriginalTransform
    {
        get => _originalTransform ?? default;
        set => _originalTransform = value;
    }

    private Transform? _originalTransform = null;

    public Vector3 rotation = Vector3.Zero;
    public Vector3 position = Vector3.Zero;
    public Vector3 scale = Vector3.Zero;
    public StructsTransforms StructsTransform = new()
    {
        Position = Vector3.Zero,
        Rotation = Quaternion.Zero,
        Scale = Vector3.One
    };

    public LightTransformCapability(Entity parent,
        GameInputService gameInputService,
        ConfigurationService configurationService,
        HistoryService historyService,
        PosingOverlayWindow window,
        LightWindow lightWindow)
        : base(parent)
    {
        _overlayWindow = window;
        _gameInputService = gameInputService;
        _configurationService = configurationService;
        _historyService = historyService;
        _lightWindow = lightWindow;

        Transform = new Transform
        {
            Position = GameLight.SpawnPosition,
            Rotation = GameLight.SpawnRotation,
            Scale = GameLight.SpawnScale
        };

        IsAdvancedGismoVisible = _configurationService.Configuration.Posing.IsAdvancedGizmoEnabled;

        _lastSnapProps = ReadProps();

        Widget = new LightTransformWidget(this);
    }

    public void Redo()
        => Entity.EntityManager.RedoSelected();

    public void Undo()
        => Entity.EntityManager.UndoSelected();

    public unsafe void Reset(bool generateSnapshot = true, bool clearHistStack = true)
    {
        StructsTransform.Position = Light.GameLight.GameLight->Transform.Position = Light.GameLight.SpawnPosition;
        StructsTransform.Rotation = Light.GameLight.GameLight->Transform.Rotation = Light.GameLight.SpawnRotation;
        StructsTransform.Scale = Light.GameLight.GameLight->Transform.Scale = Light.GameLight.SpawnScale;

        Transform = new Transform()
        {
            Position = Light.GameLight.SpawnPosition,
            Rotation = Light.GameLight.SpawnRotation,
            Scale = Light.GameLight.SpawnScale
        };

        rotation = Vector3.Zero;
        position = Vector3.Zero;
        scale = Vector3.Zero;

        if(clearHistStack)
            _historyService.ClearRedo(Entity.Id);

        if(generateSnapshot)
            Snapshot();
    }

    public object CaptureInitialState()
        => new LightStack(GameLight.SpawnPosition, GameLight.SpawnRotation, GameLight.SpawnScale, _propsBefore ?? ReadProps());

    // How it was before this change: the first undo goes back to that.
    private LightProps? _propsBefore;

    public void Snapshot()
    {
        var props = ReadProps();
        _propsBefore = _lastSnapProps ?? props;
        _lastSnapProps = props;
        _historyService.Snapshot(Entity.Id, this, new LightStack(StructsTransform.Position, StructsTransform.Rotation, StructsTransform.Scale, props));
    }

    /// <summary>Everything about it as it is this moment, wherever a moving light happens to be.</summary>
    public unsafe LightStack? CaptureNow()
        => GameLight.IsValid ? new LightStack(GameLight.GameLight->Transform.Position, GameLight.GameLight->Transform.Rotation, GameLight.GameLight->Transform.Scale, ReadProps()) : null;

    private LightProps? _lastSnapProps;

    private unsafe LightProps? ReadProps()
    {
        if(!GameLight.IsValid || GameLight.GameLight->RenderLight == null)
            return null;
        var r = GameLight.GameLight->RenderLight;
        float intensity = r->Intensity;
        Vector3 color = r->Color;
        // A light with a running effect (flicker...) changes every frame: remember what you set.
        if(global::Brio.Game.World.LightFxService.Instance is { } fxs && fxs.TryGet(GameLight, out var fx) && (fx.Effect != 0 || fx.Motion == 4) && fx.HasBase)
        {
            intensity = fx.BaseIntensity;
            color = fx.BaseColor;
        }
        return new LightProps(r->EmissionType, color, intensity, r->Range, r->FalloffFactor, r->FalloffType,
            r->SpotLightAngleDegrees, r->AngularFalloffDegrees, r->FlatLightSkewAngleDegrees.X, r->FlatLightSkewAngleDegrees.Y,
            r->ShadowPlaneNear, r->ShadowPlaneFar, r->CharacterShadowRange, r->LightFlags);
    }

    private unsafe void WriteProps(LightProps p)
    {
        if(!GameLight.IsValid || GameLight.GameLight->RenderLight == null)
            return;
        var r = GameLight.GameLight->RenderLight;
        r->EmissionType = p.Type;
        r->Color = p.Color;
        r->Intensity = p.Intensity;
        r->Range = p.Range;
        r->FalloffFactor = p.Falloff;
        r->FalloffType = p.FalloffMode;
        r->SpotLightAngleDegrees = p.SpotAngle;
        r->AngularFalloffDegrees = p.SpotSoftness;
        r->FlatLightSkewAngleDegrees.X = p.SkewX;
        r->FlatLightSkewAngleDegrees.Y = p.SkewY;
        r->ShadowPlaneNear = p.ShadowNear;
        r->ShadowPlaneFar = p.ShadowFar;
        r->CharacterShadowRange = p.CharacterShadowRange;
        r->LightFlags = p.Flags;
        GameLight.NeedsUpdate = true;
        if(global::Brio.Game.World.LightFxService.Instance is { } fxs && fxs.TryGet(GameLight, out var fx))
            fx.HasBase = false; // an effect picks up the restored values as its new base
        if(Entity.TryGetCapability<LightRenderingCapability>(out var rendering))
            rendering.SelectedLightType = -1; // the type buttons re-read the type
    }

    /// <summary>
    /// Called every frame the light's settings are on screen: once you finish changing a
    /// setting (let go of the slider, pick a color...), it goes into the undo history.
    /// </summary>
    public void TrackPropertyEdits()
    {
        if(ImGuiIsEditing())
            return;
        var now = ReadProps();
        if(now is null)
            return;
        if(_lastSnapProps is null)
        {
            _lastSnapProps = now; // first look: nothing to record yet
            return;
        }
        if(now != _lastSnapProps)
            Snapshot();
    }

    private static bool ImGuiIsEditing() => Dalamud.Bindings.ImGui.ImGui.IsAnyItemActive();

    public unsafe void ApplyState(object state)
    {
        var lightStack = (LightStack)state;

        rotation = lightStack.Rotation.EulerAngles;
        position = lightStack.Position;
        scale = lightStack.Scale;

        Light.GameLight.GameLight->Transform.Position = StructsTransform.Position = lightStack.Position;
        Light.GameLight.GameLight->Transform.Rotation = StructsTransform.Rotation = lightStack.Rotation;
        Light.GameLight.GameLight->Transform.Scale = StructsTransform.Scale = lightStack.Scale;

        Transform = new Transform()
        {
            Position = lightStack.Position,
            Rotation = lightStack.Rotation,
            Scale = lightStack.Scale
        };

        if(lightStack.Props is { } props)
        {
            WriteProps(props);
            _lastSnapProps = props;
        }
    }

    public unsafe void SetTransform(Transform transform)
    {
        rotation = transform.Rotation.ToEuler();
        position = transform.Position;
        scale = transform.Scale;

        Light.GameLight.GameLight->Transform.Position = StructsTransform.Position = transform.Position;
        Light.GameLight.GameLight->Transform.Rotation = StructsTransform.Rotation = transform.Rotation;
        Light.GameLight.GameLight->Transform.Scale = StructsTransform.Scale = transform.Scale;
    }
}
public record struct LightStack(StructsVector3 Position, StructsQuaternion Rotation, StructsVector3 Scale, LightProps? Props = null);

/// <summary>BillyBrio: a light's settings (not just where it is), so undo covers them too.</summary>
public record struct LightProps(
    global::Brio.Game.World.Interop.LightType Type, Vector3 Color, float Intensity, float Range, float Falloff,
    global::Brio.Game.World.Interop.FalloffType FalloffMode, float SpotAngle, float SpotSoftness, float SkewX, float SkewY,
    float ShadowNear, float ShadowFar, float CharacterShadowRange, global::Brio.Game.World.Interop.LightFlags Flags);
