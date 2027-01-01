using System;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>Where your own picture is: flat on the screen, tilted, or standing behind your characters.</summary>
public unsafe partial class FlatBackgroundRenderer
{
    public const float PictureDeep = 1.2071f; // the screen is 1 high this far away: a camera with 45 degrees
    private const float SmallestZoom = 0.02f, BiggestZoom = 20f;

    public bool PictureReady(FlatBackgroundSettings s)
        => _picture.Srv != null && s.PictureEnabled && s.PicturePath.Length > 0 && _pictureShown == s.PicturePath && _pictureH > 0 && _uiDisplay.X > 0 && _uiDisplay.Y > 0;

    private float ScreenShape => _uiDisplay.X / _uiDisplay.Y;
    private float PictureShape => _pictureW / (float)_pictureH;

    // At zoom 1 it just covers the screen.
    private Vector2 FlatSize(float zoom) => (PictureShape > ScreenShape ? new Vector2(PictureShape, 1f) : new Vector2(ScreenShape, ScreenShape / PictureShape)) * zoom;

    /// <summary>The zoom that shows all of it.</summary>
    public float WholePictureZoom => MathF.Min(ScreenShape / PictureShape, PictureShape / ScreenShape);

    public static Quaternion PictureTurn(FlatBackgroundSettings s)
        => Quaternion.CreateFromYawPitchRoll(((s.PictureInWorld ? s.PictureFacing : 0f) + s.PictureYaw) * MathF.PI / 180f, s.PicturePitch * MathF.PI / 180f, s.PictureRoll * MathF.PI / 180f);

    /// <summary>The other way around, from what the handles did.</summary>
    public static Vector3 TurnToDegrees(in Matrix4x4 m)
        => new Vector3(MathF.Atan2(m.M31, m.M33), MathF.Asin(Math.Clamp(-m.M32, -1f, 1f)), MathF.Atan2(m.M12, m.M22)) * (180f / MathF.PI);

    private bool PlacePicture(FlatBackgroundSettings s, Vector3? spot, float spread, out Vector4 u, out Vector4 v, out Vector4 w)
    {
        if(s.PictureX != 0f || s.PictureY != 0f)
            MoveOver(s);
        if(s.PictureInWorld && CameraRays(out var from, out var corner, out var across, out var down))
        {
            Vector3 eye = new(from.X, from.Y, from.Z), ray0 = new(corner.X, corner.Y, corner.Z), rayX = new(across.X, across.Y, across.Z), rayY = new(down.X, down.Y, down.Z);
            var middle = ray0 + ((rayX + rayY) * 0.5f);
            if(!s.PicturePlaced || (spot is { } here && Vector3.DistanceSquared(s.PictureSpot, here) > 100f * 100f))
                PutBehind(s, spot, spread, eye, middle, rayX.Length(), rayY.Length());
            if(s.PicturePlaced)
            {
                float tall = Math.Clamp(s.PictureTall, 0.1f, 200f);
                bool leftHanded = Vector3.Dot(Vector3.Cross(rayX, -rayY), middle) > 0f;
                return Flatten(eye, ray0, rayX, rayY, s.PictureSpot, PictureTurn(s), new Vector2(tall * PictureShape, tall), s.PictureFlip != leftHanded, out u, out v, out w);
            }
        }
        return PlaceFlat(s, Math.Clamp(s.PictureZoom, SmallestZoom, BiggestZoom), out u, out v, out w);
    }

    private bool PlaceFlat(FlatBackgroundSettings s, float zoom, out Vector4 u, out Vector4 v, out Vector4 w)
    {
        float shape = ScreenShape;
        var at = new Vector3(Math.Clamp(s.PictureMoveX, -20f, 20f), Math.Clamp(s.PictureMoveY, -20f, 20f), -PictureDeep);
        var turn = Quaternion.CreateFromYawPitchRoll(s.PictureYaw * MathF.PI / 180f, s.PicturePitch * MathF.PI / 180f, s.PictureRoll * MathF.PI / 180f);
        return Flatten(Vector3.Zero, new Vector3(-shape * 0.5f, 0.5f, -PictureDeep), new Vector3(shape, 0f, 0f), new Vector3(0f, -1f, 0f), at, turn, FlatSize(zoom), s.PictureFlip, out u, out v, out w);
    }

    // For a place (x, y) on the screen: u, v and w times (x, y, 1), and then u / w and v / w are the place in the picture.
    private bool Flatten(Vector3 eye, Vector3 ray0, Vector3 rayX, Vector3 rayY, Vector3 at, Quaternion turn, Vector2 size, bool flip, out Vector4 u, out Vector4 v, out Vector4 w)
    {
        Vector3 right = Vector3.Transform(Vector3.UnitX, turn), up = Vector3.Transform(Vector3.UnitY, turn), front = Vector3.Transform(Vector3.UnitZ, turn), away = eye - at;
        float far = -Vector3.Dot(front, away);
        u = v = w = default;
        if(MathF.Abs(far) < 0.00001f)
            return false; // exactly from the side: there's nothing to see

        Vector3 One(Vector3 ray)
        {
            float deep = Vector3.Dot(front, ray);
            float x = (((Vector3.Dot(away, right) * deep) + (far * Vector3.Dot(right, ray))) / size.X) + (0.5f * deep);
            float y = (0.5f * deep) - (((Vector3.Dot(away, up) * deep) + (far * Vector3.Dot(up, ray))) / size.Y);
            return new Vector3(flip ? deep - x : x, y, deep) * MathF.Sign(far);
        }
        Vector3 a = One(rayX), b = One(rayY), c = One(ray0);
        float most = MathF.Max(MathF.Abs(a.Z) + MathF.Abs(b.Z) + MathF.Abs(c.Z), 0.00001f);
        (a, b, c) = (a / most, b / most, c / most);
        u = new(a.X, b.X, c.X, _pictureW);
        v = new(a.Y, b.Y, c.Y, _pictureH);
        w = new(a.Z, b.Z, c.Z, 0f);
        return true;
    }

    // It starts where you'd want it: right behind them, as big as the screen, the way you're looking now.
    private void PutBehind(FlatBackgroundSettings s, Vector3? spot, float spread, Vector3 eye, Vector3 way, float wide, float high)
    {
        var level = new Vector2(way.X, way.Z);
        if(level.Length() < 0.05f * way.Length())
            return; // (straight down: where would that be)
        float far = way.Length() * 8f;
        if(spot is { } here)
            far = MathF.Max(Vector2.Dot(new Vector2(here.X - eye.X, here.Z - eye.Z), Vector2.Normalize(level)) + spread + 2f, 1f) * way.Length() / level.Length();
        float deep = far / way.Length();
        s.PictureSpot = eye + (way * deep);
        s.PictureFacing = MathF.Atan2(-level.X, -level.Y) * 180f / MathF.PI;
        s.PictureTall = Math.Clamp(MathF.Max(high * deep, wide * deep / PictureShape), 0.1f, 200f);
        s.PicturePlaced = true;
    }

    // Settings from before it could be moved freely: the same place, said in the new way.
    private void MoveOver(FlatBackgroundSettings s)
    {
        float zoom = Math.Clamp(s.PictureZoom, 1f, 8f);
        var size = FlatSize(zoom);
        var left = (size - new Vector2(ScreenShape, 1f)) * 0.5f * Vector2.Clamp(new Vector2(s.PictureX, s.PictureY), -Vector2.One, Vector2.One);
        (s.PictureZoom, s.PictureMoveX, s.PictureMoveY, s.PictureX, s.PictureY) = (zoom, s.PictureFlip ? left.X : -left.X, left.Y, 0f, 0f);
    }

    private bool Covers(FlatBackgroundSettings s, float zoom)
    {
        if(!PlaceFlat(s, zoom, out var u, out var v, out var w))
            return false;
        for(int i = 0; i < 4; i++)
        {
            var at = new Vector4(i & 1, i >> 1, 1f, 0f);
            float deep = Vector4.Dot(w, at);
            if(deep < 0.0001f || Vector4.Dot(u, at) / deep is < -0.000002f or > 1.000002f || Vector4.Dot(v, at) / deep is < -0.000002f or > 1.000002f)
                return false;
        }
        return true;
    }

    /// <summary>The smallest zoom that still covers the whole screen the way it's turned now. Null when nothing does.</summary>
    public float? CoverZoom(FlatBackgroundSettings s)
    {
        float low = SmallestZoom, high = BiggestZoom;
        if(!PictureReady(s) || !Covers(s, high))
            return null;
        for(int i = 0; i < 24; i++)
        {
            float mid = (low + high) * 0.5f;
            if(Covers(s, mid))
                high = mid;
            else
                low = mid;
        }
        return high;
    }

    /// <summary>Another perspective. A picture that filled the screen still does.</summary>
    public void TurnPicture(FlatBackgroundSettings s, float yaw, float pitch, float roll)
    {
        float? before = s.PictureInWorld ? null : CoverZoom(s);
        float over = before is { } was && s.PictureZoom >= was * 0.999f ? s.PictureZoom / was : 0f;
        (s.PictureYaw, s.PicturePitch, s.PictureRoll) = (yaw, pitch, roll);
        if(over > 0f && CoverZoom(s) is { } now)
            s.PictureZoom = Math.Clamp(now * over, SmallestZoom, BiggestZoom);
    }
}
