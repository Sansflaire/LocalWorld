using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using ImTextureID  = Dalamud.Bindings.ImGui.ImTextureID;
using D3DViewport   = Vortice.Mathematics.Viewport;

namespace LocalWorld.Viewport;

/// <summary>
/// Offscreen D3D11 model renderer.  Renders into a fixed-size RenderTargetView that
/// is exposed as an ImGui texture (SrvHandle) for display via ImGui.Image.
///
/// Threading: Draw(), UploadMeshes(), and SetDiffuseTexture() must be called on the
/// framework/game thread (i.e. from UiBuilder.Draw or Framework.RunOnFrameworkThread).
/// </summary>
public sealed unsafe class ViewportRenderer : IDisposable
{
    // ── Config ────────────────────────────────────────────────────────────────

    public readonly int  Width;
    public readonly int  Height;
    public readonly OrbitCamera Camera = new();

    // ImGui texture backed by the SRV — valid after TryInit succeeds
    public ImTextureID? SrvHandle { get; private set; }
    public bool         IsReady   => _deviceReady;

    // ── D3D11 resources ───────────────────────────────────────────────────────

    private ID3D11Device?              _device;
    private ID3D11DeviceContext?       _context;
    private ID3D11Texture2D?           _rtTex;
    private ID3D11RenderTargetView?    _rtv;
    private ID3D11ShaderResourceView?  _srv;
    private ID3D11Texture2D?           _dsTex;
    private ID3D11DepthStencilView?    _dsv;
    private ID3D11VertexShader?        _vs;
    private ID3D11PixelShader?         _ps;
    private ID3D11InputLayout?         _inputLayout;
    private ID3D11Buffer?              _cbuffer;
    private ID3D11RasterizerState?     _rasterizer;
    private ID3D11DepthStencilState?   _depthState;
    private ID3D11BlendState?          _blendState;
    private bool                       _deviceReady;

    // ── Diffuse texture ───────────────────────────────────────────────────────

    private ID3D11Texture2D?          _defaultTex;    // 1×1 white fallback
    private ID3D11ShaderResourceView? _defaultSrv;
    private ID3D11SamplerState?       _sampler;
    private ID3D11Texture2D?          _ownedDiffuseTex; // texture we created ourselves
    private ID3D11ShaderResourceView? _ownedDiffuseSrv;
    private ID3D11ShaderResourceView? _diffuseSrv;    // external SRV (AddRef'd)
    private nint                      _diffuseSrvRaw;  // cached to detect changes

    // ── Mesh list ─────────────────────────────────────────────────────────────

    private readonly List<GpuMesh> _meshes = new();

    private sealed class GpuMesh : IDisposable
    {
        public required ID3D11Buffer Vb;
        public required ID3D11Buffer Ib;
        public          int          IndexCount;
        public void Dispose() { Vb.Dispose(); Ib.Dispose(); }
    }

    // ── Cbuffer layout ────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct CbFrame
    {
        public Matrix4x4 WorldViewProj;
        public Matrix4x4 World;
        public Vector4   EyePos;   // xyz = world-space camera pos, w = unused
    }

    // ── Shaders (inline HLSL) ─────────────────────────────────────────────────

    private const string VsSource = @"
struct VSIn  { float3 pos : POSITION; float3 norm : NORMAL; float2 uv : TEXCOORD0; };
struct VSOut { float4 pos : SV_Position; float3 wpos : TEXCOORD0; float3 norm : TEXCOORD1; float2 uv : TEXCOORD2; };
cbuffer PerFrame : register(b0) { float4x4 WorldViewProj; float4x4 World; float4 EyePos; };
VSOut main(VSIn v) {
    VSOut o;
    float4 wp = mul(float4(v.pos, 1.0), World);
    o.wpos = wp.xyz;
    o.pos  = mul(float4(v.pos, 1.0), WorldViewProj);
    // Explicit dot products instead of (float3x3) cast — avoids AMD RDNA4 shader compiler bug
    o.norm = normalize(float3(
        dot(v.norm, float3(World[0].x, World[1].x, World[2].x)),
        dot(v.norm, float3(World[0].y, World[1].y, World[2].y)),
        dot(v.norm, float3(World[0].z, World[1].z, World[2].z))
    ));
    o.uv   = v.uv;  // FFXIV UV is DX convention (V=0 at top) — no flip needed
    return o;
}";

    private const string PsSource = @"
Texture2D    gDiffuse : register(t0);
SamplerState gSampler : register(s0);
struct VSOut { float4 pos : SV_Position; float3 wpos : TEXCOORD0; float3 norm : TEXCOORD1; float2 uv : TEXCOORD2; };
cbuffer PerFrame : register(b0) { float4x4 WorldViewProj; float4x4 World; float4 EyePos; };
float4 main(VSOut p) : SV_Target {
    float4 tex = gDiffuse.Sample(gSampler, p.uv);
    float3 N = normalize(p.norm);
    float3 V = normalize(EyePos.xyz - p.wpos);

    // Hemisphere ambient: warm ground, cool sky
    float hemi = N.y * 0.5 + 0.5;
    float3 ambient = lerp(float3(0.18, 0.13, 0.10), float3(0.18, 0.22, 0.32), hemi);

    // Warm key light (upper-left-front)
    float3 L   = normalize(float3(-0.6, 1.0, 0.8));
    float  ndl = saturate(dot(N, L));
    float3 key = float3(1.0, 0.92, 0.80) * ndl * 0.75;

    // Cool fill from below-right
    float3 L2   = normalize(float3(0.8, -0.5, 0.3));
    float  ndl2 = saturate(dot(N, L2));
    float3 fill = float3(0.30, 0.40, 0.55) * ndl2 * 0.25;

    // Rim (fresnel against view)
    float  rim    = pow(1.0 - saturate(dot(N, V)), 2.5);
    float3 rimCol = float3(0.35, 0.55, 0.90) * rim * 0.55;

    float3 light = ambient + key + fill + rimCol;
    float3 col   = tex.rgb * light;
    return float4(col, tex.a);
}";

    // ── Constructor ───────────────────────────────────────────────────────────

    public ViewportRenderer(int width, int height)
    {
        Width  = width;
        Height = height;
    }

    // ── Init (lazy, called on framework thread) ───────────────────────────────

    private bool TryInit()
    {
        try
        {
            var kernelDevice = Device.Instance();
            if (kernelDevice == null) return false;

            nint devicePtr = (nint)kernelDevice->D3D11Forwarder;
            if (devicePtr == 0) return false;

            _device = new ID3D11Device(devicePtr);
            _device.AddRef();
            _context = _device.ImmediateContext;

            CreateRenderTarget();
            CompileAndBuildPipeline();

            _deviceReady = true;
            Plugin.Log.Info($"[LocalWorld] ViewportRenderer ready ({Width}×{Height}).");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LocalWorld] ViewportRenderer init failed.");
            return false;
        }
    }

    private void CreateRenderTarget()
    {
        // Color target
        var rtDesc = new Texture2DDescription
        {
            Width             = (uint)Width,
            Height            = (uint)Height,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Default,
            BindFlags         = BindFlags.RenderTarget | BindFlags.ShaderResource,
        };
        _rtTex = _device!.CreateTexture2D(rtDesc);
        _rtv   = _device.CreateRenderTargetView(_rtTex);
        _srv   = _device.CreateShaderResourceView(_rtTex);

        // ImGui reads the SRV pointer directly as a texture ID (D3D11 backend)
        nint srvPtr = _srv.NativePointer;
        SrvHandle   = Unsafe.As<nint, ImTextureID>(ref srvPtr);

        // Depth buffer
        var dsDesc = new Texture2DDescription
        {
            Width             = (uint)Width,
            Height            = (uint)Height,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.D32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Default,
            BindFlags         = BindFlags.DepthStencil,
        };
        _dsTex = _device.CreateTexture2D(dsDesc);
        _dsv   = _device.CreateDepthStencilView(_dsTex);

        // Constant buffer
        var cbDesc = new BufferDescription
        {
            ByteWidth      = (uint)Marshal.SizeOf<CbFrame>(),
            Usage          = ResourceUsage.Dynamic,
            BindFlags      = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write,
        };
        _cbuffer = _device.CreateBuffer(cbDesc);

        // 1×1 white default diffuse texture
        var whiteDesc = new Texture2DDescription
        {
            Width             = 1,
            Height            = 1,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Immutable,
            BindFlags         = BindFlags.ShaderResource,
        };
        byte[] white = [255, 255, 255, 255];
        fixed (byte* pW = white)
        {
            var sub = new SubresourceData { DataPointer = (nint)pW, RowPitch = 4 };
            _defaultTex = _device.CreateTexture2D(whiteDesc, [sub]);
        }
        _defaultSrv = _device.CreateShaderResourceView(_defaultTex);
    }

    private void CompileAndBuildPipeline()
    {
        // Compile shaders
        var vsBlob = Compiler.Compile(VsSource, "main", "viewport_vs", "vs_5_0");
        var psBlob = Compiler.Compile(PsSource, "main", "viewport_ps", "ps_5_0");

        _vs = _device!.CreateVertexShader(vsBlob.Span);
        _ps = _device.CreatePixelShader(psBlob.Span);

        // Input layout matching our float[8] stride: pos3 + norm3 + uv2
        InputElementDescription[] layout =
        [
            new("POSITION", 0, Format.R32G32B32_Float, 0,  0, InputClassification.PerVertexData, 0),
            new("NORMAL",   0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
            new("TEXCOORD", 0, Format.R32G32_Float,    24, 0, InputClassification.PerVertexData, 0),
        ];
        _inputLayout = _device.CreateInputLayout(layout, vsBlob.Span);

        // Rasterizer — backface cull
        _rasterizer = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode              = FillMode.Solid,
            CullMode              = CullMode.Back,
            FrontCounterClockwise = true,
            DepthClipEnable       = true,
        });

        // Depth-stencil — standard less-than depth test
        _depthState = _device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable    = true,
            DepthWriteMask = DepthWriteMask.All,
            DepthFunc      = ComparisonFunction.Less,
            StencilEnable  = false,
        });

        // Blend — opaque
        var bd = new BlendDescription();
        bd.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable           = false,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blendState = _device.CreateBlendState(bd);

        // Texture sampler — wrap, linear filter
        _sampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter         = Filter.MinMagMipLinear,
            AddressU       = TextureAddressMode.Wrap,
            AddressV       = TextureAddressMode.Wrap,
            AddressW       = TextureAddressMode.Wrap,
            MaxAnisotropy  = 1,
            ComparisonFunc = ComparisonFunction.Never,
            MaxLOD         = float.MaxValue,
        });
    }

    // ── Texture management ────────────────────────────────────────────────────

    /// <summary>Set the diffuse texture SRV (nint from Dalamud IDalamudTextureWrap.ImGuiHandle).
    /// Pass 0 to use the default 1×1 white texture. Safe to call every frame.</summary>
    public void SetDiffuseTexture(nint srvPtr)
    {
        if (srvPtr == _diffuseSrvRaw) return;

        // Release old borrowed reference
        if (_diffuseSrv != null)
        {
            _diffuseSrv.Release();
            _diffuseSrv = null;
        }

        _diffuseSrvRaw = srvPtr;

        if (srvPtr != 0)
        {
            _diffuseSrv = new ID3D11ShaderResourceView(srvPtr);
            _diffuseSrv.AddRef(); // take our own reference
        }
    }

    // ── Owned texture upload (from ModelLoader raw bytes) ────────────────────

    /// <summary>Upload a diffuse texture from raw .tex file bytes. Call on the framework thread.</summary>
    public unsafe void UploadTexture(byte[] rawTex, int w, int h, Format dxgiFormat)
    {
        if (!_deviceReady && !TryInit()) return;

        _ownedDiffuseSrv?.Dispose();
        _ownedDiffuseTex?.Dispose();
        _ownedDiffuseSrv = null;
        _ownedDiffuseTex = null;

        if (rawTex == null || w <= 0 || h <= 0) return;

        // OffsetToSurface[0] at bytes 28–31 is the ABSOLUTE file offset to mip-0 data.
        // Confirmed from Lumina TextureBuffer.FromStream: reader.BaseStream.Position = header.OffsetToSurface[0]
        // This is different from LodOffset[0] at bytes 16–19.
        uint imgStart = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawTex.AsSpan(28));
        if (imgStart == 0 || imgStart >= (uint)rawTex.Length)
        {
            // Fallback: header is always 80 bytes; image data starts right after
            imgStart = 80u;
        }
        if (imgStart >= (uint)rawTex.Length) return;

        // Row pitch for the first mip level
        bool compressed = dxgiFormat is Format.BC1_UNorm or Format.BC2_UNorm or Format.BC3_UNorm;
        uint blockBytes = dxgiFormat == Format.BC1_UNorm ? 8u : 16u;
        uint rowPitch   = compressed
            ? (uint)Math.Max(1, (w + 3) / 4) * blockBytes
            : (uint)w * 4u;

        try
        {
            fixed (byte* pData = rawTex.AsSpan((int)imgStart))
            {
                var desc = new Texture2DDescription
                {
                    Width             = (uint)w,
                    Height            = (uint)h,
                    MipLevels         = 1,
                    ArraySize         = 1,
                    Format            = dxgiFormat,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage             = ResourceUsage.Immutable,
                    BindFlags         = BindFlags.ShaderResource,
                };
                var sub = new SubresourceData { DataPointer = (nint)pData, RowPitch = rowPitch };
                _ownedDiffuseTex = _device!.CreateTexture2D(desc, [sub]);
                _ownedDiffuseSrv = _device.CreateShaderResourceView(_ownedDiffuseTex);
                Plugin.Log.Info($"[LocalWorld] Diffuse tex uploaded: {w}×{h} fmt={dxgiFormat}");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] UploadTexture failed: {ex.Message}");
            _ownedDiffuseSrv?.Dispose(); _ownedDiffuseSrv = null;
            _ownedDiffuseTex?.Dispose(); _ownedDiffuseTex = null;
        }
    }

    // ── Mesh upload ───────────────────────────────────────────────────────────

    /// <summary>Upload mesh data to the GPU. Call on the framework thread.</summary>
    public void UploadMeshes((float[] verts, ushort[] indices)[] meshes, Vector3 center, float scale)
    {
        if (!_deviceReady && !TryInit()) return;

        // Release old meshes
        foreach (var m in _meshes) m.Dispose();
        _meshes.Clear();

        foreach (var (rawVerts, indices) in meshes)
        {
            if (rawVerts.Length == 0 || indices.Length == 0) continue;

            // Re-center and scale each vertex position (normals unchanged, UVs unchanged)
            var verts = new float[rawVerts.Length];
            for (int i = 0; i < rawVerts.Length; i += 8)
            {
                verts[i + 0] = (rawVerts[i + 0] - center.X) * scale;
                verts[i + 1] = (rawVerts[i + 1] - center.Y) * scale;
                verts[i + 2] = (rawVerts[i + 2] - center.Z) * scale;
                verts[i + 3] = rawVerts[i + 3];
                verts[i + 4] = rawVerts[i + 4];
                verts[i + 5] = rawVerts[i + 5];
                verts[i + 6] = rawVerts[i + 6];
                verts[i + 7] = rawVerts[i + 7];
            }

            fixed (float* pV = verts)
            fixed (ushort* pI = indices)
            {
                var vb = CreateBuffer(new BufferDescription
                {
                    ByteWidth = (uint)(verts.Length * sizeof(float)),
                    Usage     = ResourceUsage.Immutable,
                    BindFlags = BindFlags.VertexBuffer,
                }, (nint)pV);

                var ib = CreateBuffer(new BufferDescription
                {
                    ByteWidth = (uint)(indices.Length * sizeof(ushort)),
                    Usage     = ResourceUsage.Immutable,
                    BindFlags = BindFlags.IndexBuffer,
                }, (nint)pI);

                _meshes.Add(new GpuMesh { Vb = vb, Ib = ib, IndexCount = indices.Length });
            }
        }

        Camera.Reset(2.5f);
        Plugin.Log.Info($"[LocalWorld] Viewport: {_meshes.Count} mesh(es) uploaded.");
    }

    private ID3D11Buffer CreateBuffer(BufferDescription desc, nint dataPtr)
    {
        var subData = new SubresourceData { DataPointer = dataPtr, RowPitch = desc.ByteWidth };
        return _device!.CreateBuffer(desc, subData);
    }

    // ── Render ────────────────────────────────────────────────────────────────

    /// <summary>Render one frame into the offscreen texture. Call on the framework thread.</summary>
    public void Draw()
    {
        if (!_deviceReady && !TryInit()) return;
        if (_rtv == null || _dsv == null || _context == null) return;

        var ctx = _context;

        // Clear color + depth — matches PanacheUI Panel dark bg
        ctx.ClearRenderTargetView(_rtv, new Color4(0.07f, 0.08f, 0.12f, 1.0f));
        ctx.ClearDepthStencilView(_dsv, DepthStencilClearFlags.Depth, 1.0f, 0);

        if (_meshes.Count == 0) return;

        // Pipeline state
        ctx.OMSetRenderTargets(new[] { _rtv }, _dsv);
        ctx.RSSetViewport(new D3DViewport(0, 0, Width, Height, 0f, 1f));
        ctx.RSSetState(_rasterizer);
        ctx.OMSetDepthStencilState(_depthState, 0);
        ctx.OMSetBlendState(_blendState);
        ctx.IASetInputLayout(_inputLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vs);
        ctx.PSSetShader(_ps);
        ctx.GSSetShader(null);

        // Update per-frame cbuffer
        var wvp    = Camera.GetViewProj((float)Width / Height);
        var eye    = Camera.EyePosition;
        var cbData = new CbFrame { WorldViewProj = wvp, World = Matrix4x4.Identity, EyePos = new Vector4(eye, 0f) };
        var mapped = ctx.Map(_cbuffer!, MapMode.WriteDiscard);
        mapped.AsSpan<CbFrame>(1)[0] = cbData;
        ctx.Unmap(_cbuffer!);
        ctx.VSSetConstantBuffer(0, _cbuffer);
        ctx.PSSetConstantBuffer(0, _cbuffer);

        // Bind diffuse texture + sampler (owned > external > default white)
        var diffSrv = _ownedDiffuseSrv ?? _diffuseSrv ?? _defaultSrv;
        ctx.PSSetShaderResources(0, new[] { diffSrv });
        ctx.PSSetSamplers(0, new[] { _sampler });

        // Draw each mesh
        const uint stride = 32u; // 8 floats × 4 bytes
        const uint offset = 0u;
        foreach (var mesh in _meshes)
        {
            ctx.IASetVertexBuffer(0, mesh.Vb, stride, offset);
            ctx.IASetIndexBuffer(mesh.Ib, Format.R16_UInt, 0);
            ctx.DrawIndexed((uint)mesh.IndexCount, 0, 0);
        }

        // Unbind SRVs and RTV so we don't leave them bound when ImGui renders
        ctx.PSSetShaderResources(0, new ID3D11ShaderResourceView?[] { null });
        ctx.PSSetSamplers(0, new ID3D11SamplerState?[] { null });
        ctx.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), (ID3D11DepthStencilView?)null);
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        foreach (var m in _meshes) m.Dispose();
        _meshes.Clear();

        // Release borrowed diffuse SRV reference
        if (_diffuseSrv != null) { _diffuseSrv.Release(); _diffuseSrv = null; }

        _ownedDiffuseSrv?.Dispose();
        _ownedDiffuseTex?.Dispose();
        _sampler?.Dispose();
        _defaultSrv?.Dispose();
        _defaultTex?.Dispose();
        _blendState?.Dispose();
        _depthState?.Dispose();
        _rasterizer?.Dispose();
        _inputLayout?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        _cbuffer?.Dispose();
        _dsv?.Dispose();
        _dsTex?.Dispose();
        _srv?.Dispose();
        _rtv?.Dispose();
        _rtTex?.Dispose();

        _context = null;
        if (_device != null)
        {
            _device.Release();
            _device = null;
        }
    }
}
