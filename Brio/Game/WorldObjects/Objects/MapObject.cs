using Brio.Core;
using Brio.Resources;
using System;
using System.Numerics;

using BrioBgObjectEx = Brio.Game.WorldObjects.Interop.BgObjectEx;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneDrawObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Brio.Game.WorldObjects.Objects;

/// <summary>
/// BillyBrio: a piece of the map itself (a wall, a lamp post, a venue's table...) or an
/// event object (like a seasonal event's big tree) that you picked in GPose so you can hide,
/// move, turn or resize it. Brio doesn't own it: the game made it and keeps it, so "removing"
/// it from your scene just puts it back how it was. Everything is put back when you leave GPose.
/// Finding the map's pieces is ported from Ktisis (GPL-3.0, github.com/ktisis-tools/Ktisis).
/// </summary>
public unsafe class MapObject : WorldObject
{
    private nint _draw;            // the model (a map piece, or an event object's model)
    private nint _game;            // event objects: the game object it belongs to (0 for map pieces)
    private readonly bool _isBg;   // map-piece style model (vs. a character-style model)

    private readonly Transform _mapTransform;
    private readonly byte _mapTransparency;
    private readonly bool _mapVisible;
    private readonly Vector3 _gamePosition;
    private readonly float _gameRotation;
    private readonly float _gameScale;
    private bool _hidden;
    private bool _moved;
    private bool _released;

    public BrioBgObjectEx* BgObject => _isBg ? (BrioBgObjectEx*)_draw : null;

    /// <summary>Where the map put it: how a saved scene finds the same piece again.</summary>
    public Vector3 MapPosition => _mapTransform.Position;
    public bool IsEventObject => _game != 0;

    public override WorldObjectType ObjectType => WorldObjectType.MapObject;
    public override string FriendlyName { get; protected set; } = "Map Object";
    public override string FriendlyPath
    {
        get
        {
            if(string.IsNullOrEmpty(field))
            {
                if(!Path.EndsWith(".mdl", StringComparison.Ordinal))
                    return field = FriendlyName;
                var info = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(Path);
                if(info != null)
                    FriendlyName = info.Name;
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            return field;
        }
        set;
    }

    public override nint Address => _released ? 0 : _draw;

    /// <summary>
    /// The map can drop a piece while you're in GPose (rarely). MapObjectPicker checks the map
    /// every couple of seconds and calls this, so we never touch one that's gone.
    /// </summary>
    public bool StillOnMap { get; set; } = true;

    public override bool IsValid => !_released && _draw != 0 && StillOnMap;

    private SceneObject* Obj => (SceneObject*)_draw;

    public override bool IsVisible
    {
        get => !IsValid || !_hidden;
        set
        {
            _hidden = !value;
            if(!IsValid)
                return;
            if(_isBg)
            {
                BgObject->Transparency = value ? _mapTransparency == 255 ? (byte)0 : _mapTransparency : (byte)255;
                if(value && _hideHard)
                    ((SceneDrawObject*)_draw)->IsVisible = _mapVisible;
            }
            else
                ((SceneDrawObject*)_draw)->IsVisible = value && _mapVisible;
        }
    }

    public MapObject(nint drawAddress, string path, nint gameObject = 0, string? name = null)
    {
        _draw = drawAddress;
        _game = gameObject;
        _isBg = Obj->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.BgObject;
        Path = path;
        if(!string.IsNullOrEmpty(name))
            FriendlyName = name;

        _mapTransform = new Transform { Position = Obj->Position, Rotation = Obj->Rotation, Scale = Obj->Scale };
        _mapTransparency = _isBg ? BgObject->Transparency : (byte)0;
        _mapVisible = ((SceneDrawObject*)_draw)->IsVisible;
        _hidden = _isBg && _mapTransparency == 255;

        if(_game != 0)
        {
            var go = (GameObjectStruct*)_game;
            _gamePosition = go->Position;
            _gameRotation = go->Rotation;
            _gameScale = go->Scale;
        }

        Transform = _mapTransform;
        OriginalTransform = _mapTransform;
    }

    public override Transform GetTransform()
    {
        if(!IsValid) return Transform;
        return new Transform { Position = Obj->Position, Rotation = Obj->Rotation, Scale = Obj->Scale };
    }

    public override void SetTransform(Transform transform)
    {
        Transform = transform;
        _moved = !transform.Equals(_mapTransform);
        Apply(transform);
    }

    private void Apply(Transform transform)
    {
        if(!IsValid) return;
        Obj->Position = transform.Position;
        Obj->Rotation = transform.Rotation;
        Obj->Scale = transform.Scale;

        if(_isBg)
        {
            if(BgObject->ModelResourceHandle != null)
            {
                BgObject->UpdateCulling();
                BgObject->UpdateTransforms();
            }
        }
        else if(_game != 0)
        {
            // Event objects: the game object leads, so move it too (it only knows its turn left/right).
            var go = (GameObjectStruct*)_game;
            go->Position = transform.Position;
            var fwd = Vector3.Transform(Vector3.UnitZ, transform.Rotation);
            go->Rotation = MathF.Atan2(fwd.X, fwd.Z);
            go->Scale = transform.Scale.Y;
        }
    }

    /// <summary>
    /// Called every frame: event objects get put back by the game now and then, so we keep
    /// them how you set them.
    /// </summary>
    public void Keep()
    {
        if(!IsValid)
            return;

        if(_isBg)
        {
            // Some pieces (event decorations in animated groups) get put back by the game every
            // frame: keep re-applying what you set.
            var bg = BgObject;
            bool fought = false;
            if(_hidden && bg->Transparency != 255)
            {
                bg->Transparency = 255;
                fought = true;
                _hideHard = true; // fading it out doesn't stick: switch it off completely too
            }
            if(_hidden && _hideHard && ((SceneDrawObject*)_draw)->IsVisible)
                ((SceneDrawObject*)_draw)->IsVisible = false;
            if(_moved)
            {
                var o = Obj;
                if(Vector3.DistanceSquared(o->Position, Transform.Position) > 1e-6f
                    || Vector3.DistanceSquared(o->Scale, Transform.Scale) > 1e-6f
                    || MathF.Abs(Quaternion.Dot(o->Rotation, Transform.Rotation)) < 0.99999f)
                {
                    Apply(Transform);
                    fought = true;
                }
            }
            if(fought && !_loggedFight)
            {
                _loggedFight = true;
                Brio.Log.Information($"[Map objects] The game keeps putting {FriendlyName} ({Path}) back, so BillyBrio re-applies your changes every frame.");
            }
            return;
        }

        if(_moved)
        {
            Obj->Position = Transform.Position;
            Obj->Rotation = Transform.Rotation;
            Obj->Scale = Transform.Scale;
        }
        if(_hidden && ((SceneDrawObject*)_draw)->IsVisible)
            ((SceneDrawObject*)_draw)->IsVisible = false;
    }

    private bool _loggedFight;
    private bool _hideHard;

    public void SetOutline(bool on)
    {
        if(!IsValid) return;
        if(_isBg)
            BgObject->HighlightFlags = on ? (byte)0x43 : (byte)0x03; // yellow outline / none
        else if(_game != 0)
            ((GameObjectStruct*)_game)->Highlight(on ? FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectHighlightColor.Yellow : FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectHighlightColor.None);
    }

    /// <summary>Puts it back exactly how the map had it.</summary>
    public void PutBack()
    {
        if(!IsValid) return;
        try
        {
            _hidden = false;
            _moved = false;
            SetOutline(false);
            if(_isBg)
            {
                BgObject->Transparency = _mapTransparency;
                if(_hideHard)
                    ((SceneDrawObject*)_draw)->IsVisible = _mapVisible;
                _hideHard = false;
            }
            else
                ((SceneDrawObject*)_draw)->IsVisible = _mapVisible;

            Obj->Position = _mapTransform.Position;
            Obj->Rotation = _mapTransform.Rotation;
            Obj->Scale = _mapTransform.Scale;
            if(_isBg && BgObject->ModelResourceHandle != null)
            {
                BgObject->UpdateCulling();
                BgObject->UpdateTransforms();
            }
            if(_game != 0)
            {
                var go = (GameObjectStruct*)_game;
                go->Position = _gamePosition;
                go->Rotation = _gameRotation;
                go->Scale = _gameScale;
            }
            Transform = _mapTransform;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Map objects] Couldn't put a map piece back.");
        }
    }

    // Brio never frees a map piece: the game owns it.
    public override void Destroy() => PutBack();

    public override void Dispose()
    {
        PutBack();
        _released = true;
        _draw = 0;
        _game = 0;
        GC.SuppressFinalize(this);
    }
}
