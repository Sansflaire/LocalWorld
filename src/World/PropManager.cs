using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

using Dalamud.Plugin.Ipc;

using Vortice.Direct3D11;
using Vortice.DXGI;

using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

namespace LocalWorld.World;

/// <summary>
/// Manages the lifecycle of placed bg/ props.
/// All public methods must be called on the framework/game thread.
/// </summary>
public sealed class PropManager : IDisposable
{
    private const int MaxProps = 50;

    private readonly List<WorldProp>         _props      = new();
    private readonly List<WorldMeshLoader>   _loaders    = new(); // parallel to _props
    private          uint                    _nextId     = 1;
    private          ID3D11Device?           _device;
    private          bool                    _disposed;
    private readonly Configuration           _config;
    private          bool                    _suppressSave; // set during batch load to avoid N writes

    // IPC — LocalCollidables calls LocalWorld.GetAllPropBounds() to get world-space AABBs.
    private ICallGateProvider<string>? _ipcPropBounds;

    /// <summary>
    /// Immutable render snapshot — rebuilt every framework tick, read atomically by the
    /// render thread.  Contains pre-built world matrices and a copied mesh array per prop
    /// so the render thread never touches the live _props list or WorldProp.Meshes.
    /// </summary>
    private volatile PropRenderItem[] _renderSnapshot = Array.Empty<PropRenderItem>();

    public IReadOnlyList<WorldProp> Props => _props;

    /// <summary>Thread-safe render snapshot. Render thread reads this instead of Props.</summary>
    internal PropRenderItem[] RenderSnapshot => _renderSnapshot;

    /// <summary>VP matrix cached on the framework thread — safe to read from the render hook.</summary>
    internal Matrix4x4 CachedVP = Matrix4x4.Identity;

    public PropManager(Configuration config)
    {
        _config = config;

        try
        {
            _ipcPropBounds = Plugin.PluginInterface.GetIpcProvider<string>("LocalWorld.GetAllPropBounds");
            _ipcPropBounds.RegisterFunc(BuildPropBoundsJson);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[LocalWorld] PropManager: IPC registration failed");
        }
    }

    // ── Public API ────────────────────────────────────────────────────────────

    public uint Place(string mdlPath, Vector3 position, float rotationY = 0f, float scale = 1f)
    {
        if (_disposed) { Plugin.Log.Warning("[LocalWorld] PropManager.Place called after dispose"); return 0; }
        if (string.IsNullOrWhiteSpace(mdlPath)) { Plugin.Log.Warning("[LocalWorld] PropManager.Place: empty path"); return 0; }
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
        { Plugin.Log.Warning($"[LocalWorld] PropManager.Place: non-finite position {position}"); return 0; }
        scale = Math.Clamp(scale, 0.001f, 1000f);
        if (_props.Count >= MaxProps)
        {
            Plugin.Log.Warning($"[LocalWorld] PropManager.Place: prop cap ({MaxProps}) reached — placement refused.");
            return 0;
        }

        uint id   = _nextId++;
        var  prop = new WorldProp(id, mdlPath, position, rotationY, scale);
        var  ldr  = new WorldMeshLoader(mdlPath);
        _props.Add(prop);
        _loaders.Add(ldr);
        Plugin.Log.Info($"[LocalWorld] PropManager.Place: id={id} path={mdlPath}");
        if (!_suppressSave) SaveCurrentScene();
        return id;
    }

    public void Remove(uint id)
    {
        if (id == 0) return;
        int idx = _props.FindIndex(p => p.Id == id);
        if (idx < 0) return;
        try { _loaders[idx]?.Dispose(); } catch { }
        try { _props[idx]?.Dispose(); }   catch { }
        _props.RemoveAt(idx);
        _loaders.RemoveAt(idx);
        SaveCurrentScene();
    }

    public void RemoveAll()
    {
        // Clear the render snapshot first so the render thread stops drawing these props
        // before their GPU buffers are freed.  The volatile write is visible to the render
        // thread on the very next read (before any of the Dispose calls below).
        _renderSnapshot = Array.Empty<PropRenderItem>();

        for (int i = 0; i < _props.Count; i++)
        {
            try { _loaders[i]?.Dispose(); } catch { }
            try { _props[i]?.Dispose(); }   catch { }
        }
        _props.Clear();
        _loaders.Clear();
        Plugin.Log.Info("[LocalWorld] PropManager.RemoveAll");
    }

    /// <summary>
    /// Removes all props AND saves the empty scene — use for explicit user clear.
    /// (RemoveAll alone does not save, so props survive zone transitions.)
    /// </summary>
    public void ClearAndSave()
    {
        RemoveAll();
        SaveCurrentScene();
    }

    public int Count => _props.Count;

    /// <summary>
    /// Place multiple props in one batch. Writes config only once at the end.
    /// </summary>
    public void PlaceBatch(IEnumerable<(string mdlPath, Vector3 position, float rotationY, float scale)> props)
    {
        _suppressSave = true;
        try
        {
            foreach (var (mdlPath, position, rotationY, scale) in props)
                Place(mdlPath, position, rotationY, scale);
        }
        finally
        {
            _suppressSave = false;
        }
        // Single save after all props are added
        SaveCurrentScene();
    }

    // ── Framework tick — uploads GPU buffers when loaders finish ──────────────

    public void Tick()
    {
        if (_disposed) return;

        // Cache VP matrix here on the framework thread — safe game memory access.
        // PropRenderer reads this instead of calling Control.Instance() inside the render hook,
        // where SEH exceptions from unsafe pointer access can't be caught and kill the game.
        try
        {
            unsafe
            {
                var ctrl = Control.Instance();
                if (ctrl != null)
                    CachedVP = ctrl->ViewProjectionMatrix;
            }
        }
        catch { /* leave CachedVP at its last good value */ }

        if (_props.Count == 0) return;

        // Lazy-acquire D3D11 device
        if (_device == null)
        {
            try
            {
                unsafe
                {
                    var kd = Device.Instance();
                    if (kd == null) return;
                    nint ptr = (nint)kd->D3D11Forwarder;
                    if (ptr == 0) return;
                    _device = new ID3D11Device(ptr);
                    _device.AddRef();
                }
            }
            catch { return; }
        }

        for (int i = 0; i < _props.Count; i++)
        {
            var prop = _props[i];
            var ldr  = _loaders[i];
            if (prop.IsLoaded || !ldr.IsReady) continue;

            if (ldr.Error != null)
            {
                prop.LoadError = ldr.Error;
                prop.IsLoaded  = true;
                Plugin.Log.Warning($"[LocalWorld] Prop {prop.Id} load failed: {ldr.Error}");
                continue;
            }

            try
            {
                // Upload one GPU texture per material slot. Null entry = white fallback.
                var matSrvs = new (ID3D11Texture2D? Tex, ID3D11ShaderResourceView? Srv)[ldr.MatTextures.Length];
                for (int mi = 0; mi < ldr.MatTextures.Length; mi++)
                {
                    var td = ldr.MatTextures[mi];
                    if (td.HasValue)
                        UploadTexture(td.Value.Raw, td.Value.Width, td.Value.Height, td.Value.Fmt,
                                      out matSrvs[mi].Tex, out matSrvs[mi].Srv);
                }

                foreach (var (verts, indices, matIdx) in ldr.Meshes)
                {
                    var mesh = CreateMesh(verts, indices);
                    if (mesh == null) continue;

                    // Assign per-mesh texture from its material slot (AddRef so each Dispose is independent)
                    int slot = matIdx < matSrvs.Length ? matIdx : 0;
                    var (slotTex, slotSrv) = matSrvs[slot];
                    if (slotSrv != null && slotTex != null)
                    {
                        slotTex.AddRef(); slotSrv.AddRef();
                        mesh.TexSrv = new ID3D11ShaderResourceView(slotSrv.NativePointer);
                        mesh.TexTex = new ID3D11Texture2D(slotTex.NativePointer);
                    }
                    prop.Meshes.Add(mesh);
                }

                // Release the "master" references — each mesh now holds its own AddRef'd copy
                foreach (var (t, s) in matSrvs) { s?.Dispose(); t?.Dispose(); }

                prop.TexDiag  = ldr.TexDiag;
                prop.MeshMin  = ldr.MeshMin;
                prop.MeshMax  = ldr.MeshMax;
                prop.IsLoaded = true;
                int texCount = matSrvs.Count(x => x.Srv != null);
                Plugin.Log.Info($"[LocalWorld] Prop {prop.Id} GPU-ready: {prop.Meshes.Count} mesh(es), {texCount}/{ldr.MatTextures.Length} textures, bounds={prop.MeshMin:F1}→{prop.MeshMax:F1}");
            }
            catch (Exception ex)
            {
                prop.LoadError = ex.Message;
                prop.IsLoaded  = true;
                Plugin.Log.Error(ex, $"[LocalWorld] Prop {prop.Id} GPU upload failed");
            }
        }

        // Rebuild render snapshot — atomic volatile reference swap.
        // The render thread reads _renderSnapshot and never touches _props directly,
        // so RemoveAll() + _props.Clear() on this thread cannot race with an iteration.
        // Meshes are copied (ToArray) so the snapshot holds its own array — immune to
        // WorldProp.Dispose() clearing the live Meshes list.
        var snap = new List<PropRenderItem>(_props.Count);
        foreach (var p in _props)
        {
            if (!p.IsLoaded || p.Meshes.Count == 0 || p.LoadError != null) continue;
            var world = Matrix4x4.CreateScale(p.Scale)
                      * Matrix4x4.CreateRotationY(p.RotationY)
                      * Matrix4x4.CreateTranslation(p.Position);
            snap.Add(new PropRenderItem(world, p.Meshes.ToArray()));
        }
        _renderSnapshot = snap.ToArray();
    }

    private unsafe void UploadTexture(byte[] raw, int w, int h, Format fmt,
                                      out ID3D11Texture2D? tex, out ID3D11ShaderResourceView? srv)
    {
        tex = null; srv = null;
        if (_device == null) return;
        try
        {
            // OffsetToSurface[0] at bytes 28–31 = absolute file offset to mip-0 pixel data
            uint imgStart = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(28));
            if (imgStart == 0 || imgStart >= (uint)raw.Length) imgStart = 80u;
            if (imgStart >= (uint)raw.Length) return;

            bool  compressed = fmt is Format.BC1_UNorm or Format.BC2_UNorm or Format.BC3_UNorm;
            uint  blockBytes = fmt == Format.BC1_UNorm ? 8u : 16u;
            uint  rowPitch   = compressed ? (uint)Math.Max(1, (w + 3) / 4) * blockBytes : (uint)w * 4u;

            fixed (byte* pData = raw.AsSpan((int)imgStart))
            {
                var desc = new Texture2DDescription
                {
                    Width             = (uint)w, Height = (uint)h,
                    MipLevels         = 1, ArraySize = 1, Format = fmt,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage             = ResourceUsage.Immutable,
                    BindFlags         = BindFlags.ShaderResource,
                };
                var sub = new SubresourceData { DataPointer = (nint)pData, RowPitch = rowPitch };
                tex = _device.CreateTexture2D(desc, [sub]);
                srv = _device.CreateShaderResourceView(tex);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] PropManager.UploadTexture failed: {ex.Message}");
            srv?.Dispose(); srv = null;
            tex?.Dispose(); tex = null;
        }
    }

    private PropMesh? CreateMesh(float[] verts, ushort[] indices)
    {
        if (_device == null || verts.Length == 0 || indices.Length == 0) return null;

        const int Stride = 8 * 4; // 8 floats × 4 bytes
        var vbDesc = new BufferDescription
        {
            ByteWidth = (uint)(verts.Length * 4),
            Usage     = ResourceUsage.Immutable,
            BindFlags = BindFlags.VertexBuffer,
        };
        var ibDesc = new BufferDescription
        {
            ByteWidth = (uint)(indices.Length * 2),
            Usage     = ResourceUsage.Immutable,
            BindFlags = BindFlags.IndexBuffer,
        };

        ID3D11Buffer vb, ib;
        unsafe
        {
            fixed (float*  pV = verts)
            fixed (ushort* pI = indices)
            {
                var vSub = new SubresourceData { DataPointer = (nint)pV, RowPitch = (uint)(verts.Length * 4) };
                var iSub = new SubresourceData { DataPointer = (nint)pI, RowPitch = (uint)(indices.Length * 2) };
                vb = _device.CreateBuffer(vbDesc, vSub);
                ib = _device.CreateBuffer(ibDesc, iSub);
            }
        }
        return new PropMesh(vb, ib, indices.Length);
    }

    // ── Scene persistence ─────────────────────────────────────────────────────

    /// <summary>
    /// Rebuilds and saves the current scene's PropEntry list from in-memory props.
    /// Called after every Place or Remove.  RemoveAll (zone change) does NOT call this
    /// so the saved scene survives zone transitions and can be reloaded on zone-in.
    /// </summary>
    private void SaveCurrentScene()
    {
        try
        {
            var tid = Plugin.ClientState.TerritoryType;
            var scene = _config.Scenes.FirstOrDefault(s => s.TerritoryId == tid);
            if (scene == null)
            {
                scene = new Scene { TerritoryId = tid };
                _config.Scenes.Add(scene);
            }
            scene.Props = _props.Select(p => new PropEntry
            {
                ModelPath = p.MdlPath,
                X         = p.Position.X,
                Y         = p.Position.Y,
                Z         = p.Position.Z,
                Rotation  = p.RotationY,
                Scale     = p.Scale,
            }).ToList();
            Plugin.PluginInterface.SavePluginConfig(_config);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[LocalWorld] PropManager.SaveCurrentScene failed");
        }
    }

    // ── IPC — collision bounds ────────────────────────────────────────────────

    /// <summary>
    /// Returns a JSON array of world-space AABB data for all currently loaded props.
    /// Called by LocalCollidables via IPC to populate its barrier volume list.
    /// Format: [{"id":N,"cx":F,"cy":F,"cz":F,"ex":F,"ey":F,"ez":F}, ...]
    /// cx/cy/cz = world-space AABB center, ex/ey/ez = world-space AABB half-extents.
    /// </summary>
    private string BuildPropBoundsJson()
    {
        var sb = new StringBuilder("[");
        bool first = true;
        foreach (var p in _props)
        {
            if (!p.IsLoaded || p.LoadError != null || p.MeshMin == p.MeshMax) continue;
            var world = Matrix4x4.CreateScale(p.Scale)
                      * Matrix4x4.CreateRotationY(p.RotationY)
                      * Matrix4x4.CreateTranslation(p.Position);
            var (wMin, wMax) = TransformAabb(p.MeshMin, p.MeshMax, world);
            float cx = (wMin.X + wMax.X) * 0.5f, cy = (wMin.Y + wMax.Y) * 0.5f, cz = (wMin.Z + wMax.Z) * 0.5f;
            float ex = (wMax.X - wMin.X) * 0.5f, ey = (wMax.Y - wMin.Y) * 0.5f, ez = (wMax.Z - wMin.Z) * 0.5f;
            if (!first) sb.Append(',');
            sb.Append($"{{\"id\":{p.Id},\"cx\":{cx:F4},\"cy\":{cy:F4},\"cz\":{cz:F4},\"ex\":{ex:F4},\"ey\":{ey:F4},\"ez\":{ez:F4}}}");
            first = false;
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>Transforms a model-space AABB by a world matrix, returning the world-space AABB.</summary>
    private static (Vector3 Min, Vector3 Max) TransformAabb(Vector3 modelMin, Vector3 modelMax, Matrix4x4 w)
    {
        Span<Vector3> c = stackalloc Vector3[8];
        c[0] = Vector3.Transform(new Vector3(modelMin.X, modelMin.Y, modelMin.Z), w);
        c[1] = Vector3.Transform(new Vector3(modelMax.X, modelMin.Y, modelMin.Z), w);
        c[2] = Vector3.Transform(new Vector3(modelMin.X, modelMax.Y, modelMin.Z), w);
        c[3] = Vector3.Transform(new Vector3(modelMax.X, modelMax.Y, modelMin.Z), w);
        c[4] = Vector3.Transform(new Vector3(modelMin.X, modelMin.Y, modelMax.Z), w);
        c[5] = Vector3.Transform(new Vector3(modelMax.X, modelMin.Y, modelMax.Z), w);
        c[6] = Vector3.Transform(new Vector3(modelMin.X, modelMax.Y, modelMax.Z), w);
        c[7] = Vector3.Transform(new Vector3(modelMax.X, modelMax.Y, modelMax.Z), w);
        var min = c[0]; var max = c[0];
        for (int i = 1; i < 8; i++) { min = Vector3.Min(min, c[i]); max = Vector3.Max(max, c[i]); }
        return (min, max);
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveAll();
        try { _device?.Dispose(); } catch { }
        _device = null;
    }
}
