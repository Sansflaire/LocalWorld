using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Hooking;
using Dalamud.Plugin.Services;

using Dalamud.Bindings.ImGui;

using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using ImTextureID = Dalamud.Bindings.ImGui.ImTextureID;
using D3DViewport  = Vortice.Mathematics.Viewport;

namespace LocalWorld.World;

/// <summary>
/// Hooks OMSetRenderTargets (vtable[33]) for scene-pass detection only.
/// Renders world-space props into an owned R8G8B8A8_UNorm offscreen texture
/// (same safe format as ViewportRenderer), then displays it via
/// ImGui.GetBackgroundDrawList().AddImage() — no game RTV/DSV ever touched.
///
/// WHY: Binding the game's MSAA DSV with any non-MSAA RTV crashes AMD RDNA4's
/// shader JIT (amdxx64.dll+5EABB).  The safe pattern, confirmed by ViewportRenderer,
/// is to draw exclusively into our own non-MSAA textures and composite via ImGui.
/// See D3D11_RENDERING_RESEARCH.md §27 for the full explanation.
/// </summary>
internal sealed unsafe class PropRenderer : IDisposable
{
    // ── Delegate / hook types ─────────────────────────────────────────────────

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void OMSetRTDelegate(nint ctx, uint numViews, nint* ppRTVs, nint pDSV);

    // ── Cbuffer layout ────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct CbFrame
    {
        public Matrix4x4 WorldViewProj;  // 64 bytes
        public Matrix4x4 World;          // 64 bytes
        public Vector4   EyePos;         // 16 bytes — layout filler
    }

    // ── HLSL — mirrors ViewportRenderer's safe shaders exactly ────────────────

    private const string VsSrc = @"
cbuffer PerFrame : register(b0) { float4x4 WorldViewProj; float4x4 World; float4 EyePos; };
struct VI  { float3 pos : POSITION; float3 norm : NORMAL; float2 uv : TEXCOORD0; };
struct VO  { float4 pos : SV_Position; float3 wpos : TEXCOORD0; float3 norm : TEXCOORD1; float2 uv : TEXCOORD2; };
VO main(VI v) {
    VO o;
    float4 wp = mul(float4(v.pos, 1.0), World);
    o.wpos = wp.xyz;
    o.pos  = mul(float4(v.pos, 1.0), WorldViewProj);
    o.norm = normalize(float3(
        dot(v.norm, float3(World[0].x, World[1].x, World[2].x)),
        dot(v.norm, float3(World[0].y, World[1].y, World[2].y)),
        dot(v.norm, float3(World[0].z, World[1].z, World[2].z))
    ));
    o.uv = v.uv;
    return o;
}";

    private const string PsSrc = @"
Texture2D    gDiffuse : register(t0);
SamplerState gSampler : register(s0);
struct VO { float4 pos : SV_Position; float3 wpos : TEXCOORD0; float3 norm : TEXCOORD1; float2 uv : TEXCOORD2; };
float4 main(VO p) : SV_Target {
    float4 albedo = gDiffuse.Sample(gSampler, p.uv);
    float3 N = normalize(p.norm);
    float  h   = N.y * 0.5 + 0.5;
    float3 amb = lerp(float3(0.50,0.48,0.46), float3(0.58,0.62,0.72), h);
    float3 L   = normalize(float3(-0.5, 0.9, 0.6));
    float3 key = float3(1.0, 0.95, 0.88) * saturate(dot(N, L)) * 0.42;
    float3 L2  = normalize(float3(0.7, -0.4, 0.3));
    float3 fil = float3(0.35, 0.45, 0.65) * saturate(dot(N, L2)) * 0.18;
    return float4((amb + key + fil) * albedo.rgb, albedo.a);
}";

    // Depth-occlusion variant (MSAA) — diffuse at t0, MSAA game depth at t1.
    private const string PsMsaaDepthSrc = @"
Texture2D         gDiffuse  : register(t0);
Texture2DMS<float> GameDepth : register(t1);
SamplerState      gSampler  : register(s0);
struct VO { float4 pos : SV_Position; float3 wpos : TEXCOORD0; float3 norm : TEXCOORD1; float2 uv : TEXCOORD2; };
float4 main(VO p) : SV_Target {
    float gameDepth = GameDepth.Load(int2(p.pos.xy), 0);
    if (gameDepth > p.pos.z) discard;
    float4 albedo = gDiffuse.Sample(gSampler, p.uv);
    float3 N = normalize(p.norm);
    float  h   = N.y * 0.5 + 0.5;
    float3 amb = lerp(float3(0.50,0.48,0.46), float3(0.58,0.62,0.72), h);
    float3 L   = normalize(float3(-0.5, 0.9, 0.6));
    float3 key = float3(1.0, 0.95, 0.88) * saturate(dot(N, L)) * 0.42;
    float3 L2  = normalize(float3(0.7, -0.4, 0.3));
    float3 fil = float3(0.35, 0.45, 0.65) * saturate(dot(N, L2)) * 0.18;
    return float4((amb + key + fil) * albedo.rgb, albedo.a);
}";

    // Depth-occlusion variant (non-MSAA) — diffuse at t0, non-MSAA game depth at t1.
    private const string PsDepthSrc = @"
Texture2D         gDiffuse  : register(t0);
Texture2D<float>  GameDepth : register(t1);
SamplerState      gSampler  : register(s0);
struct VO { float4 pos : SV_Position; float3 wpos : TEXCOORD0; float3 norm : TEXCOORD1; float2 uv : TEXCOORD2; };
float4 main(VO p) : SV_Target {
    float gameDepth = GameDepth.Load(int3(int2(p.pos.xy), 0));
    if (gameDepth > p.pos.z) discard;
    float4 albedo = gDiffuse.Sample(gSampler, p.uv);
    float3 N = normalize(p.norm);
    float  h   = N.y * 0.5 + 0.5;
    float3 amb = lerp(float3(0.50,0.48,0.46), float3(0.58,0.62,0.72), h);
    float3 L   = normalize(float3(-0.5, 0.9, 0.6));
    float3 key = float3(1.0, 0.95, 0.88) * saturate(dot(N, L)) * 0.42;
    float3 L2  = normalize(float3(0.7, -0.4, 0.3));
    float3 fil = float3(0.35, 0.45, 0.65) * saturate(dot(N, L2)) * 0.18;
    return float4((amb + key + fil) * albedo.rgb, albedo.a);
}";

    // ── D3D11 pipeline resources ──────────────────────────────────────────────

    private ID3D11Device?            _dev;
    private ID3D11DeviceContext?     _ctx;
    private nint                     _ctxPtr;

    private ID3D11VertexShader?      _vs;
    private ID3D11PixelShader?       _ps;            // no depth occlusion (fallback)
    private ID3D11PixelShader?       _psMsaaDepth;   // with Texture2DMS game-depth occlusion (MSAA path)
    private ID3D11PixelShader?       _psDepth;       // with Texture2D game-depth occlusion (non-MSAA path)
    private ID3D11InputLayout?       _il;
    private ID3D11Buffer?            _cb;
    private ID3D11RasterizerState?   _rs;
    private ID3D11DepthStencilState? _ds;    // depth enabled — used with own non-MSAA depth buffer
    private ID3D11BlendState?        _blend;
    private ID3D11SamplerState?      _sampler;
    private ID3D11Texture2D?         _defaultTex;  // 1×1 white fallback
    private ID3D11ShaderResourceView? _defaultSrv;

    // ── Game depth SRV (Texture2DMS — for world occlusion) ───────────────────

    private ID3D11ShaderResourceView? _gameDepthSrv;   // SRV wrapping the game's MSAA scene depth
    private nint                       _gameDepthDsvKey; // _heldDsv value when SRV was created (change detector)
    private bool                       _gameDepthIsMsaa; // true if MSAA → use _psMsaaDepth

    // ── Owned overlay texture (R8G8B8A8_UNorm + D32_Float, non-MSAA, AMD safe) ─

    private int                       _overlayW;
    private int                       _overlayH;
    private ID3D11Texture2D?          _overlayTex;
    private ID3D11RenderTargetView?   _overlayRtv;
    private ID3D11ShaderResourceView? _overlaySrv;
    private ID3D11Texture2D?          _overlayDsTex;
    private ID3D11DepthStencilView?   _overlayDsv;
    private ImTextureID               _overlaySrvHandle;

    // ── Hook ──────────────────────────────────────────────────────────────────

    private Hook<OMSetRTDelegate>? _hook;

    // ── Scene-pass detection (hook captures DSV candidates during scene pass) ────
    // We track up to MaxDsvCandidates unique DSV pointers seen while hasDsv=true.
    // At the scene→UI transition we AddRef all of them.  TryCreateGameDepthSrv()
    // then tries each one and keeps only the one that matches the display resolution.

    private const int MaxDsvCandidates = 8;

    private bool  _inScenePass;
    private bool  _sceneCaptureDone;
    private nint  _heldDsv;            // AddRef'd main-scene DSV — not used for rendering directly
    private readonly nint[] _dsvCandidates    = new nint[MaxDsvCandidates];
    private int              _dsvCandidateCount;   // valid entries in _dsvCandidates[]

    // ── Lifecycle guard ───────────────────────────────────────────────────────

    private volatile bool _disposed;
    private bool          _pipelineReady;

    // ── Prop reference ────────────────────────────────────────────────────────

    private PropManager? _propManager;

    // ── Init ──────────────────────────────────────────────────────────────────

    public PropRenderer(IGameInteropProvider interop)
    {
        try
        {
            var kd = Device.Instance();
            if (kd == null) { Plugin.Log.Warning("[LocalWorld] PropRenderer: kernel device null"); return; }

            nint devPtr = (nint)kd->D3D11Forwarder;
            if (devPtr == 0) { Plugin.Log.Warning("[LocalWorld] PropRenderer: D3D11Forwarder null"); return; }

            _dev = new ID3D11Device(devPtr);
            _dev.AddRef();
            _ctx    = _dev.ImmediateContext;
            _ctxPtr = _ctx.NativePointer;

            BuildPipeline();
            if (!_pipelineReady)
            {
                Plugin.Log.Warning("[LocalWorld] PropRenderer: pipeline build failed, rendering disabled.");
                return;
            }

            InstallHook(interop);
            Plugin.Log.Info("[LocalWorld] PropRenderer initialized (overlay mode — AMD RDNA4 safe).");
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LocalWorld] PropRenderer init failed.");
        }
    }

    public void SetPropManager(PropManager pm) => _propManager = pm;

    // ── Diagnostics ───────────────────────────────────────────────────────────

    internal bool   DbgPipelineReady    => _pipelineReady;
    internal bool   DbgSceneCaptureDone => _sceneCaptureDone;
    internal bool   DbgInScenePass      => _inScenePass;
    internal nint   DbgHeldDsv          => _heldDsv;
    internal int    DbgHookFireCount    => _dbgHookFireCount;
    internal int    DbgScenePassCount   => _dbgScenePassCount;
    internal int    DbgCaptureCount     => _dbgCaptureCount;
    internal int    DbgDrawCount        => _dbgDrawCount;
    internal string DbgLastFail         => _dbgLastFail;
    internal bool   DbgDepthSrvActive    => _gameDepthSrv != null;
    internal int    DbgDsvCandidateCount => _dsvCandidateCount;

    private int    _dbgHookFireCount;
    private int    _dbgScenePassCount;
    private int    _dbgCaptureCount;
    private int    _dbgDrawCount;
    private string _dbgLastFail   = "none";
    private bool   _dbgLoggedDrawing;

    // ── Pipeline build ────────────────────────────────────────────────────────

    private void BuildPipeline()
    {
        var vsBlob = Compiler.Compile(VsSrc, "main", "prop_vs", "vs_5_0");
        var psBlob = Compiler.Compile(PsSrc, "main", "prop_ps", "ps_5_0");
        _vs = _dev!.CreateVertexShader(vsBlob.Span);
        _ps = _dev.CreatePixelShader(psBlob.Span);

        // Depth-occlusion PSes — compiled separately so failure doesn't block the main pipeline.
        try
        {
            var blob = Compiler.Compile(PsMsaaDepthSrc, "main", "prop_ps_depth_msaa", "ps_5_0");
            _psMsaaDepth = _dev.CreatePixelShader(blob.Span);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] PropRenderer: MSAA depth PS compile failed ({ex.Message})");
            _psMsaaDepth = null;
        }
        try
        {
            var blob = Compiler.Compile(PsDepthSrc, "main", "prop_ps_depth", "ps_5_0");
            _psDepth = _dev.CreatePixelShader(blob.Span);
            Plugin.Log.Info("[LocalWorld] PropRenderer: depth-occlusion PSes compiled OK.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] PropRenderer: non-MSAA depth PS compile failed ({ex.Message})");
            _psDepth = null;
        }

        InputElementDescription[] layout =
        [
            new("POSITION", 0, Format.R32G32B32_Float, 0,  0, InputClassification.PerVertexData, 0),
            new("NORMAL",   0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
            new("TEXCOORD", 0, Format.R32G32_Float,    24, 0, InputClassification.PerVertexData, 0),
        ];
        _il = _dev.CreateInputLayout(layout, vsBlob.Span);

        _cb = _dev.CreateBuffer(new BufferDescription
        {
            ByteWidth      = (uint)Marshal.SizeOf<CbFrame>(),
            Usage          = ResourceUsage.Dynamic,
            BindFlags      = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write,
        });

        _rs = _dev.CreateRasterizerState(new RasterizerDescription
        {
            FillMode              = FillMode.Solid,
            CullMode              = CullMode.None,
            FrontCounterClockwise = false,
            DepthClipEnable       = true,
        });

        _ds = _dev.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable    = true,
            DepthWriteMask = DepthWriteMask.All,
            DepthFunc      = ComparisonFunction.Greater,   // FFXIV uses reversed-Z (near=1, far=0)
            StencilEnable  = false,
        });

        var bd = new BlendDescription();
        bd.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable           = false,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blend = _dev.CreateBlendState(bd);

        _sampler = _dev!.CreateSamplerState(new SamplerDescription
        {
            Filter         = Filter.MinMagMipLinear,
            AddressU       = TextureAddressMode.Wrap,
            AddressV       = TextureAddressMode.Wrap,
            AddressW       = TextureAddressMode.Wrap,
            MaxAnisotropy  = 1,
            ComparisonFunc = ComparisonFunction.Never,
            MaxLOD         = float.MaxValue,
        });

        // 1×1 white fallback texture for props with no texture data
        unsafe
        {
            uint white = 0xFFFFFFFF;
            var sub = new SubresourceData { DataPointer = (nint)(&white), RowPitch = 4 };
            _defaultTex = _dev.CreateTexture2D(new Texture2DDescription
            {
                Width = 1, Height = 1, MipLevels = 1, ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
            }, [sub]);
            _defaultSrv = _dev.CreateShaderResourceView(_defaultTex);
        }

        if (_vs != null && _ps != null && _il != null && _cb != null &&
            _rs != null && _ds != null && _blend != null &&
            _sampler != null && _defaultSrv != null)
            _pipelineReady = true;
        else
            Plugin.Log.Warning("[LocalWorld] PropRenderer: one or more pipeline objects null after BuildPipeline");
    }

    // ── Vtable hook (scene detection only — no draw calls ever inside) ────────

    private void InstallHook(IGameInteropProvider interop)
    {
        if (_ctxPtr == 0) return;
        nint* vtable = *(nint**)_ctxPtr;
        _hook = interop.HookFromAddress<OMSetRTDelegate>(vtable[33], OMSetRTDetour);
        _hook.Enable();
        Plugin.Log.Info("[LocalWorld] PropRenderer: OMSetRenderTargets hook installed (scene detection only).");
    }

    private void OMSetRTDetour(nint ctx, uint numViews, nint* ppRTVs, nint pDSV)
    {
        // ALWAYS call Original first — never issue draw commands from inside this detour.
        _hook?.Original(ctx, numViews, ppRTVs, pDSV);

        try
        {
            System.Threading.Interlocked.Increment(ref _dbgHookFireCount);
            if (!_disposed && _pipelineReady)
            {
                bool hasDsv = pDSV != 0;
                if (hasDsv)
                {
                    if (!_inScenePass)
                    {
                        System.Threading.Interlocked.Increment(ref _dbgScenePassCount);
                        _inScenePass       = true;
                        _sceneCaptureDone  = false;
                        _dsvCandidateCount = 0;
                    }
                    // Add to unique-DSV candidate list (linear dedup, max MaxDsvCandidates)
                    bool found = false;
                    for (int i = 0; i < _dsvCandidateCount; i++)
                        if (_dsvCandidates[i] == pDSV) { found = true; break; }
                    if (!found && _dsvCandidateCount < MaxDsvCandidates)
                        _dsvCandidates[_dsvCandidateCount++] = pDSV;
                }
                else if (_inScenePass && !_sceneCaptureDone && _dsvCandidateCount > 0)
                {
                    // Scene→UI transition: freeze the candidate list.
                    // TryCreateGameDepthSrv() will iterate them and pick the display-sized one.
                    // _heldDsv is set to the winner's AddRef'd pointer inside that function.
                    _inScenePass      = false;
                    _sceneCaptureDone = true;
                    System.Threading.Interlocked.Increment(ref _dbgCaptureCount);
                }
            }
        }
        catch { }
    }

    // ── TryCreateGameDepthSrv — build Texture2DMS SRV from captured scene DSV ──
    // FFXIV's depth texture has BIND_SHADER_RESOURCE (required by embedded HBAO+/GFSDK_SSAO).
    // That means we can wrap it as Texture2DMS<float> and sample it in the prop PS.

    // Iterate through all DSV candidates captured this frame.
    // Pick the first one whose underlying texture matches the display resolution.
    // Sets _heldDsv (AddRef'd) to the winner so ReleaseHeld() works as before.
    private void TryCreateGameDepthSrv()
    {
        _gameDepthSrv?.Dispose();
        _gameDepthSrv    = null;
        _gameDepthDsvKey = 0;
        _gameDepthIsMsaa = false;

        if (_dsvCandidateCount == 0 || _dev == null) return;

        for (int ci = 0; ci < _dsvCandidateCount; ci++)
        {
            nint dsvPtr = _dsvCandidates[ci];
            if (dsvPtr == 0) continue;
            try
            {
                var dsvWrap  = new ID3D11DepthStencilView(dsvPtr);
                dsvWrap.AddRef();
                var dsvDesc  = dsvWrap.Description;
                var view     = dsvWrap.QueryInterface<ID3D11View>();
                var resource = view.Resource;
                view.Dispose();
                dsvWrap.Dispose();

                var tex     = resource.QueryInterface<ID3D11Texture2D>();
                resource.Dispose();
                var texDesc = tex.Description;
                int samples = (int)texDesc.SampleDescription.Count;

                // Skip textures that are too small to be the main scene depth buffer.
                if (texDesc.Width < (uint)(_overlayW / 2) || texDesc.Height < (uint)(_overlayH / 2))
                {
                    tex.Dispose();
                    continue;   // try next candidate
                }

                // Map DSV format → SRV-readable format
                var srvFmt = dsvDesc.Format switch
                {
                    Format.D32_Float            => Format.R32_Float,
                    Format.D24_UNorm_S8_UInt    => Format.R24_UNorm_X8_Typeless,
                    Format.D32_Float_S8X24_UInt => Format.R32_Float_X8X24_Typeless,
                    Format.D16_UNorm            => Format.R16_UNorm,
                    _                           => Format.Unknown,
                };
                if (srvFmt == Format.Unknown)
                {
                    Plugin.Log.Warning($"[LocalWorld] Depth SRV candidate {ci}: unhandled format {dsvDesc.Format}.");
                    tex.Dispose();
                    continue;
                }

                bool isMsaa = samples > 1;
                var srvDesc = new ShaderResourceViewDescription
                {
                    Format        = srvFmt,
                    ViewDimension = isMsaa
                        ? ShaderResourceViewDimension.Texture2DMultisampled
                        : ShaderResourceViewDimension.Texture2D,
                };
                if (!isMsaa)
                    srvDesc.Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 };

                _gameDepthSrv    = _dev.CreateShaderResourceView(tex, srvDesc);
                _gameDepthDsvKey = dsvPtr;
                _gameDepthIsMsaa = isMsaa;
                tex.Dispose();   // SRV holds texture ref internally; DSV candidates stay alive in game's own refs

                Plugin.Log.Info($"[LocalWorld] Game depth SRV: candidate {ci}/{_dsvCandidateCount} matched — fmt={srvFmt}, MSAA={isMsaa} ({samples}×), {texDesc.Width}×{texDesc.Height}. Depth occlusion ACTIVE.");
                return;   // done — found our depth buffer
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning($"[LocalWorld] Game depth SRV candidate {ci} failed: {ex.Message}");
            }
        }

        Plugin.Log.Warning($"[LocalWorld] Game depth SRV: none of {_dsvCandidateCount} candidates matched display size {_overlayW}×{_overlayH} — depth occlusion disabled.");
    }

    // ── EnsureOverlay — lazy create/resize owned overlay textures ─────────────

    private void EnsureOverlay(int w, int h)
    {
        if (_overlayTex != null && _overlayW == w && _overlayH == h) return;

        // Dispose stale resources
        _overlaySrv?.Dispose();   _overlaySrv   = null;
        _overlayRtv?.Dispose();   _overlayRtv   = null;
        _overlayTex?.Dispose();   _overlayTex   = null;
        _overlayDsv?.Dispose();   _overlayDsv   = null;
        _overlayDsTex?.Dispose(); _overlayDsTex = null;

        // Color target — R8G8B8A8_UNorm, non-MSAA: confirmed AMD RDNA4 safe (ViewportRenderer uses same)
        _overlayTex = _dev!.CreateTexture2D(new Texture2DDescription
        {
            Width             = (uint)w,
            Height            = (uint)h,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Default,
            BindFlags         = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        _overlayRtv = _dev.CreateRenderTargetView(_overlayTex);
        _overlaySrv = _dev.CreateShaderResourceView(_overlayTex);

        // Get ImTextureID from SRV pointer — same pattern as ViewportRenderer
        nint srvPtr = _overlaySrv.NativePointer;
        _overlaySrvHandle = Unsafe.As<nint, ImTextureID>(ref srvPtr);

        // Depth target — D32_Float, non-MSAA: matches overlay RTV sample count → no AMD mismatch
        _overlayDsTex = _dev.CreateTexture2D(new Texture2DDescription
        {
            Width             = (uint)w,
            Height            = (uint)h,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.D32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Default,
            BindFlags         = BindFlags.DepthStencil,
        });
        _overlayDsv = _dev.CreateDepthStencilView(_overlayDsTex);

        _overlayW = w;
        _overlayH = h;
        Plugin.Log.Info($"[LocalWorld] PropRenderer: overlay {w}×{h} created.");
    }

    // ── RenderProps — called from Plugin.DrawUI (UiBuilder.Draw) ─────────────

    internal void RenderProps()
    {
        if (_disposed || !_pipelineReady || _ctx == null || _dev == null || _propManager == null) return;
        if (_vs == null || _ps == null || _il == null || _cb == null ||
            _rs == null || _ds == null || _blend == null) return;
        if (!_sceneCaptureDone) return;

        // Invalidate the cached depth SRV if its DSV pointer is no longer in the current
        // candidate set — this happens on buffer resize / scene reconstruction.
        if (_gameDepthSrv != null && _gameDepthDsvKey != 0)
        {
            bool stillValid = false;
            for (int i = 0; i < _dsvCandidateCount; i++)
                if (_dsvCandidates[i] == _gameDepthDsvKey) { stillValid = true; break; }
            if (!stillValid)
            {
                _gameDepthSrv.Dispose(); _gameDepthSrv = null;
                _gameDepthDsvKey = 0; _gameDepthIsMsaa = false;
            }
        }

        var snap = _propManager.RenderSnapshot;
        if (snap.Length == 0) { _dbgLastFail = "anyReady=false"; ReleaseHeld(); return; }

        // Try to read the VP matrix directly from the game camera on the render thread —
        // this is one frame fresher than CachedVP (which is written on the framework thread)
        // and eliminates the visible prop-position drift when the camera follows a jump.
        // Fall back to CachedVP if the pointer is unavailable.
        Matrix4x4 vp;
        try
        {
            unsafe
            {
                var ctrl = Control.Instance();
                vp = ctrl != null ? ctrl->ViewProjectionMatrix : _propManager.CachedVP;
            }
        }
        catch { vp = _propManager.CachedVP; }
        if (vp.M11 == 0f && vp.M22 == 0f) { _dbgLastFail = "CachedVP-zero"; ReleaseHeld(); return; }

        var displaySize = ImGui.GetIO().DisplaySize;
        int w = Math.Max(1, (int)displaySize.X);
        int h = Math.Max(1, (int)displaySize.Y);

        try
        {
            EnsureOverlay(w, h);
            if (_overlayRtv == null || _overlayDsv == null || _overlaySrv == null)
            { _dbgLastFail = "overlay-null"; ReleaseHeld(); return; }

            // Clear overlay to fully transparent
            _ctx.ClearRenderTargetView(_overlayRtv, new Color4(0, 0, 0, 0));
            _ctx.ClearDepthStencilView(_overlayDsv, DepthStencilClearFlags.Depth, 0.0f, 0);  // reversed-Z: clear to far (0)

            // Bind our own RTV + own non-MSAA DSV via _hook.Original — bypasses our detour entirely,
            // preventing false scene-pass detection and any hook re-entrancy.
            nint rtvPtr = _overlayRtv.NativePointer;
            nint dsvPtr = _overlayDsv.NativePointer;
            _hook!.Original(_ctxPtr, 1, &rtvPtr, dsvPtr);

            // Lazy-create game depth SRV (once per unique DSV — rebuilds on buffer resize/recreate)
            // Try to find the main scene depth buffer from the candidate list (once per frame when needed)
            if (_gameDepthSrv == null && _dsvCandidateCount > 0 && (_psMsaaDepth != null || _psDepth != null))
                TryCreateGameDepthSrv();

            // Pick depth-occlusion PS based on whether the game depth buffer is MSAA or not.
            ID3D11PixelShader? depthPs = _gameDepthSrv != null
                ? (_gameDepthIsMsaa ? _psMsaaDepth : _psDepth)
                : null;
            bool useDepthOcclusion = depthPs != null;

            _ctx.RSSetViewport(new D3DViewport(0, 0, w, h, 0f, 1f));
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.IASetInputLayout(_il);
            _ctx.VSSetShader(_vs, []);
            _ctx.PSSetShader(useDepthOcclusion ? depthPs! : _ps, []);
            // t1 = game depth (if available); t0 = per-mesh diffuse (set in draw loop below)
            if (useDepthOcclusion)
                _ctx.PSSetShaderResources(1, [_gameDepthSrv]);
            _ctx.PSSetSamplers(0, [_sampler]);
            _ctx.VSSetConstantBuffers(0, [_cb]);
            _ctx.RSSetState(_rs);
            _ctx.OMSetDepthStencilState(_ds, 0);    // depth enabled — own D32_Float buffer, AMD safe
            _ctx.OMSetBlendState(_blend, null, 0xFFFFFFFF);

            foreach (var item in snap)
            {
                var cbData = new CbFrame
                {
                    WorldViewProj = Matrix4x4.Transpose(item.World * vp),
                    World         = Matrix4x4.Transpose(item.World),
                    EyePos        = Vector4.Zero,
                };

                var mapped = _ctx.Map(_cb!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                if (mapped.DataPointer != 0) { *(CbFrame*)mapped.DataPointer = cbData; _ctx.Unmap(_cb!, 0); }
                else { _ctx.Unmap(_cb!, 0); continue; }

                foreach (var mesh in item.Meshes)
                {
                    if (mesh.IsDisposed || mesh.Vb == null || mesh.Ib == null || mesh.IndexCount <= 0) continue;
                    // t0 = diffuse texture (per-mesh, or white fallback)
                    var texSrv = mesh.TexSrv ?? _defaultSrv;
                    _ctx.PSSetShaderResources(0, [texSrv]);
                    _ctx.IASetVertexBuffer(0, mesh.Vb, 32, 0);
                    _ctx.IASetIndexBuffer(mesh.Ib, Format.R16_UInt, 0);
                    _ctx.DrawIndexed((uint)mesh.IndexCount, 0, 0);
                }
            }

            System.Threading.Interlocked.Increment(ref _dbgDrawCount);
            _dbgLastFail = "ok";

            if (!_dbgLoggedDrawing)
            {
                _dbgLoggedDrawing = true;
                Plugin.Log.Info($"[LocalWorld] PropRenderer: first draw OK ({snap.Length} prop(s), overlay {w}×{h})");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LocalWorld] PropRenderer.RenderProps threw");
            _dbgLastFail = $"threw: {ex.Message}";
        }
        finally
        {
            if (_ctx != null && _hook != null)
            {
                try
                {
                    _ctx.VSSetShader(null, []);
                    _ctx.PSSetShader(null, []);
                    _ctx.PSSetShaderResources(0, new ID3D11ShaderResourceView?[2]);  // unbind t0+t1
                    _ctx.PSSetSamplers(0, new ID3D11SamplerState?[1]);
                    _ctx.IASetInputLayout(null);
                    _ctx.IASetVertexBuffer(0, null, 0, 0);
                    _ctx.IASetIndexBuffer(null, Format.R16_UInt, 0);
                    _ctx.VSSetConstantBuffers(0, new ID3D11Buffer?[1]);
                    _ctx.RSSetState(null);
                    _ctx.OMSetDepthStencilState(null, 0);
                    _ctx.OMSetBlendState(null, null, 0xFFFFFFFF);
                    // Unbind our overlay RTV+DSV via hook.Original — bypasses detour
                    _hook.Original(_ctxPtr, 0, null, 0);
                }
                catch { }
            }
            ReleaseHeld();
        }

        // Queue overlay as full-screen background image — fires later during ImGui render.
        // Transparent pixels (alpha=0) are invisible; prop pixels (alpha=1) show through.
        if (_dbgLastFail == "ok")
            ImGui.GetBackgroundDrawList().AddImage(_overlaySrvHandle, Vector2.Zero, displaySize);
    }

    private void ReleaseHeld()
    {
        _sceneCaptureDone  = false;
        _dsvCandidateCount = 0;   // clear candidates so next frame re-populates from the hook
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _disposed = true;
        _hook?.Dispose();
        ReleaseHeld();
        // Game depth SRV
        _gameDepthSrv?.Dispose();
        // Overlay resources
        _overlaySrv?.Dispose();
        _overlayRtv?.Dispose();
        _overlayTex?.Dispose();
        _overlayDsv?.Dispose();
        _overlayDsTex?.Dispose();
        // Pipeline resources
        _defaultSrv?.Dispose();
        _defaultTex?.Dispose();
        _sampler?.Dispose();
        _blend?.Dispose();
        _ds?.Dispose();
        _rs?.Dispose();
        _cb?.Dispose();
        _il?.Dispose();
        _psMsaaDepth?.Dispose();
        _psDepth?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        _ctx?.Dispose();
        _dev?.Dispose();
    }
}
