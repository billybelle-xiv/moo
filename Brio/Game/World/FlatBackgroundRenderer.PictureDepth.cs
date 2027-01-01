using Brio.Game.World.Interop;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>Your own picture, like it was really there: blurrier the further away things in it are, and lit by your lights.</summary>
public unsafe partial class FlatBackgroundRenderer
{
    private const float MostPictureBlur = 0.1f;
    private float _lensOnPicture;
    private const float UsualLight = 12f; // a new light has a brightness of 20: that should look right at 1.00
    private readonly List<(float Strength, Vector4 At, Vector4 Color, Vector4 Way)> _pictureLights = [];

    private void DeepPicture(FlatBackgroundSettings s, Vector3? spot, float spread, ref StudioParams v)
    {
        float horizon = Math.Clamp(s.PictureHorizon, 0f, 0.98f);
        v.PicDeep = new(horizon, Math.Clamp(s.PictureSharp, horizon + 0.02f, 1.5f), Math.Clamp(s.PictureDepth, 0f, 1f) * 0.06f, Math.Clamp(s.PictureGlow, 0f, 1f));
        if(!CameraRays(out var from, out var corner, out var across, out var down))
            return;
        var eye = new Vector3(from.X, from.Y, from.Z);
        var middle = corner + ((across + down) * 0.5f);
        var ahead = Vector3.Normalize(new Vector3(middle.X, middle.Y, middle.Z));

        // Where it is. One that's only on the screen gets a wall a bit behind your characters, square to the camera.
        Vector3 wall, facing;
        if(s.PictureInWorld && s.PicturePlaced)
            (wall, facing) = (s.PictureSpot, Vector3.Transform(Vector3.UnitZ, PictureTurn(s)));
        else
        {
            float away = spot is { } here ? MathF.Max(Vector3.Dot(here - eye, ahead) + spread, 0.5f) + 2f : 5f;
            (wall, facing) = (eye + (ahead * away), -ahead);
        }
        v.PicWall = new(wall, 0f);
        v.PicWallWay = new(facing, 0f);

        // The camera's own depth of field counts too.
        if(LensBlur.Instance is { } lens)
        {
            // (Someone who breathes moves the focus a hair, every frame. The soft picture is kept from one frame to the next, and that
            // would make it all over again each time.)
            float more = lens.PictureBlur(MathF.Max(Vector3.Dot(wall - eye, ahead), 0.1f));
            if(more == 0f || MathF.Abs(more - _lensOnPicture) > 0.0008f)
                _lensOnPicture = more;
            v.PicLook.Z = MathF.Min(v.PicLook.Z + _lensOnPicture, MostPictureBlur);
        }

        int lights = 0;
        if(s.PictureLit > 0f)
        {
            CollectPictureLights(wall, s.PictureLit);
            foreach(var (_, at, color, way) in _pictureLights)
            {
                if(lights == MostPictureLights)
                    break;
                fixed(StudioParams* p = &v)
                {
                    *(Vector4*)(p->LitAt + (lights * 4)) = at;
                    *(Vector4*)(p->LitColor + (lights * 4)) = color;
                    *(Vector4*)(p->LitWay + (lights * 4)) = way;
                }
                lights++;
            }
        }
        v.PicLook.Y = lights;
    }

    private void CollectPictureLights(Vector3 wall, float much)
    {
        _pictureLights.Clear();
        if(!Brio.TryGetService<LightingService>(out var lighting))
            return;
        foreach(var entity in lighting.EachLight)
        {
            if(entity.GameLight is not { IsValid: true } light)
                continue;
            var game = light.GameLight;
            if(!game->IsVisible || game->RenderLight == null)
                continue;
            var shine = game->RenderLight;
            var color = Vector3.Clamp(shine->Color, Vector3.Zero, new Vector3(200f)) * Math.Clamp(shine->Intensity, 0f, 50f) * Math.Clamp(much, 0f, 4f) / UsualLight;
            float reach = Math.Clamp(shine->Range, 0.1f, 100f), most = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
            if(!(most > 0.001f))
                continue;
            Vector3 at = light.Position;
            Quaternion turn = light.Rotation;
            float fall = 1f + (uint)shine->FalloffType; // evenly, quickly, very quickly
            var way = new Vector4(0f, 0f, 1f, -2f);
            if(shine->EmissionType is LightType.SpotLight or LightType.FlatLight)
            {
                float wide = shine->EmissionType == LightType.SpotLight ? Math.Clamp(shine->SpotLightAngleDegrees + shine->AngularFalloffDegrees, 1f, 89f) : 85f;
                way = new(Vector3.Transform(Vector3.UnitZ, turn), MathF.Cos(wide * MathF.PI / 180f));
            }
            _pictureLights.Add((most * reach / (1f + Vector3.Distance(at, wall)), new(at, reach), new(color, fall), way));
        }
        if(_pictureLights.Count > MostPictureLights)
            _pictureLights.Sort(static (a, b) => b.Strength.CompareTo(a.Strength));
    }
}
