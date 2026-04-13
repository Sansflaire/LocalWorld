using System;
using System.Numerics;

namespace LocalWorld.Viewport;

public sealed class OrbitCamera
{
    private float _azimuth   = 20f;
    private float _elevation = 20f;
    private float _distance  = 3f;

    public Vector3 Target = Vector3.Zero;

    public void OnDrag(float dx, float dy)
    {
        _azimuth   += dx * 0.4f;
        _elevation  = Math.Clamp(_elevation - dy * 0.4f, -89f, 89f);
    }

    public void OnScroll(float delta)
    {
        _distance = Math.Clamp(_distance - delta * 0.3f, 0.2f, 20f);
    }

    public void Reset(float distance = 3f)
    {
        _azimuth = 20f; _elevation = 20f; _distance = distance;
    }

    public Vector3 EyePosition { get; private set; }

    /// <summary>Returns a column-major WorldViewProj matrix suitable for HLSL mul(float4, mat).</summary>
    public Matrix4x4 GetViewProj(float aspect)
    {
        float az = _azimuth   * MathF.PI / 180f;
        float el = _elevation * MathF.PI / 180f;

        EyePosition = Target + _distance * new Vector3(
            MathF.Cos(el) * MathF.Sin(az),
            MathF.Sin(el),
            MathF.Cos(el) * MathF.Cos(az));

        var view = Matrix4x4.CreateLookAt(EyePosition, Target, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, aspect, 0.01f, 100f);

        // Transpose for HLSL row-major convention (mul(vertex, matrix))
        return Matrix4x4.Transpose(view * proj);
    }
}
