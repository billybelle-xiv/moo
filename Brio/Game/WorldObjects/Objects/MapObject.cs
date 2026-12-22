using Brio.Core;
using Brio.Resources;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System;
using System.Numerics;

using BrioBgObjectEx = Brio.Game.WorldObjects.Interop.BgObjectEx;

namespace Brio.Game.WorldObjects.Objects;

/// <summary>
/// BillyBrio: a piece of the map itself (a wall, a lamp post, a venue's table...) that you
/// picked in GPose so you can hide, move, turn or resize it. Brio doesn't own it: the game
/// made it and keeps it, so "removing" it from your scene just puts it back how it was.
/// Everything is put back when you leave GPose too.
/// Finding the map's pieces is ported from Ktisis (GPL-3.0, github.com/ktisis-tools/Ktisis).
/// </summary>
public unsafe class MapObject : WorldObject
{
    public BrioBgObjectEx* BgObject;

    private readonly Transform _mapTransform;
    private readonly byte _mapTransparency;
    private bool _released;

    /// <summary>Where the map put it: how a saved scene finds the same piece again.</summary>
    public Vector3 MapPosition => _mapTransform.Position;

    public override WorldObjectType ObjectType => WorldObjectType.MapObject;
    public override string FriendlyName { get; protected set; } = "Map Object";
    public override string FriendlyPath
    {
        get
        {
            if(string.IsNullOrEmpty(field))
            {
                var info = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(Path);
                if(info != null)
                    FriendlyName = info.Name;
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            return field;
        }
        set;
    }

    public override nint Address => _released ? 0 : (nint)BgObject;

    /// <summary>
    /// The map can drop a piece while you're in GPose (rarely). MapObjectPicker checks the map
    /// every couple of seconds and calls this, so we never touch one that's gone.
    /// </summary>
    public bool StillOnMap { get; set; } = true;

    public override bool IsValid => !_released && BgObject != null && StillOnMap;

    public override bool IsVisible
    {
        get => !IsValid || BgObject->Transparency != 255;
        set
        {
            if(IsValid)
                BgObject->Transparency = value ? _mapTransparency == 255 ? (byte)0 : _mapTransparency : (byte)255;
        }
    }

    public MapObject(nint address, string path)
    {
        BgObject = (BrioBgObjectEx*)address;
        Path = path;
        var bg = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject*)address;
        _mapTransform = new Transform { Position = bg->Position, Rotation = bg->Rotation, Scale = bg->Scale };
        _mapTransparency = BgObject->Transparency;
        Transform = _mapTransform;
        OriginalTransform = _mapTransform;
    }

    public override Transform GetTransform()
    {
        if(!IsValid) return Transform;
        var bg = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject*)BgObject;
        return new Transform { Position = bg->Position, Rotation = bg->Rotation, Scale = bg->Scale };
    }

    public override void SetTransform(Transform transform)
    {
        Transform = transform;
        if(!IsValid) return;
        var bg = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject*)BgObject;
        bg->Position = transform.Position;
        bg->Rotation = transform.Rotation;
        bg->Scale = transform.Scale;
        if(BgObject->ModelResourceHandle != null)
        {
            BgObject->UpdateCulling();
            BgObject->UpdateTransforms();
        }
    }

    public void SetOutline(bool on)
    {
        if(IsValid)
            BgObject->HighlightFlags = on ? (byte)0x43 : (byte)0x03; // yellow outline / none
    }

    /// <summary>Puts the piece back exactly how the map had it.</summary>
    public void PutBack()
    {
        if(!IsValid) return;
        try
        {
            BgObject->Transparency = _mapTransparency;
            BgObject->HighlightFlags = 0x03;
            SetTransform(_mapTransform);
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
        BgObject = null;
        GC.SuppressFinalize(this);
    }
}
