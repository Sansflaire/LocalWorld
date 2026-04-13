using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.Direct3D11;

namespace LocalWorld.World;

/// <summary>GPU buffers for a single submesh of a placed prop.</summary>
public sealed class PropMesh : IDisposable
{
    public readonly ID3D11Buffer Vb;
    public readonly ID3D11Buffer Ib;
    public readonly int          IndexCount;
    /// <summary>Diffuse texture SRV — null means "use white fallback". Owned (disposed here).</summary>
    public ID3D11ShaderResourceView? TexSrv;
    public ID3D11Texture2D?          TexTex;   // owning reference for TexSrv
    /// <summary>Set to true (volatile) at the very start of Dispose — render thread checks this
    /// before issuing any draw call to avoid use-after-free on the GPU buffers.</summary>
    public volatile bool IsDisposed;

    public PropMesh(ID3D11Buffer vb, ID3D11Buffer ib, int indexCount)
    {
        Vb = vb; Ib = ib; IndexCount = indexCount;
    }

    public void Dispose()
    {
        IsDisposed = true;   // signal render thread FIRST — before buffers are freed
        Vb.Dispose();
        Ib.Dispose();
        TexSrv?.Dispose();
        TexTex?.Dispose();
    }
}

/// <summary>A placed bg/ prop in the game world.</summary>
public sealed class WorldProp : IDisposable
{
    public readonly uint   Id;
    public readonly string MdlPath;
    public Vector3 Position;
    public float   RotationY;   // yaw, radians
    public float   Scale = 1f;

    // Set once loading completes (on framework thread)
    public List<PropMesh> Meshes    = new();
    public bool           IsLoaded;
    public string?        LoadError;
    public string         TexDiag   = "";
    /// <summary>Model-space AABB copied from WorldMeshLoader once GPU-ready.</summary>
    public Vector3 MeshMin;
    public Vector3 MeshMax;

    public WorldProp(uint id, string mdlPath, Vector3 position, float rotationY, float scale)
    {
        Id        = id;
        MdlPath   = mdlPath;
        Position  = position;
        RotationY = rotationY;
        Scale     = scale;
    }

    public void Dispose()
    {
        foreach (var m in Meshes) m.Dispose();
        Meshes.Clear();
    }
}

/// <summary>
/// Immutable snapshot of one prop's render data — built on the framework thread in
/// PropManager.Tick(), consumed read-only by the render thread in PropRenderer.
/// Mesh array is a copied snapshot of WorldProp.Meshes so the render thread never
/// touches the live list even if RemoveAll() is called concurrently.
/// </summary>
internal readonly record struct PropRenderItem(Matrix4x4 World, PropMesh[] Meshes);
