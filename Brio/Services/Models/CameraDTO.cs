using Brio.Entities.Camera;
using Brio.Files;
using Brio.Game.Camera;
using MessagePack;
using System;
using System.Numerics;

namespace Brio.Services.Models;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class CameraDTO
{
    [Key(0)] public CameraType CameraType { get; set; }

    [Key(1)] public VirtualCamera? Camera { get; set; }

    [Key(2)] public XATCameraFile? XATCamera { get; set; }

    [Key(3)] public string? ParentFolderId { get; set; }

    [Key(4)] public Vector3 RelativePosition { get; set; }

    [Key(5)] public bool IsLocked { get; set; }

    [Key(6)] public bool WasActive { get; set; }

    [Key(7)] public bool IsFaceCamera { get; set; } // no longer used, kept so older saves still read

    [Key(8)] public bool IsPreviewCamera { get; set; }

    [Key(9)] public int ColorTag { get; set; } // BillyBrio: the dot in the list

    [Key(10)] public string? Name { get; set; }

    [Key(11)] public bool IsHardLocked { get; set; }
}
