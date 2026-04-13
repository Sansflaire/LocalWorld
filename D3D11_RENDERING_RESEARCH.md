# LocalWorld — D3D11 / HLSL Rendering Research

## CORE DIRECTIVES (READ FIRST, ALWAYS)

This document is **authoritative reference** for all D3D11 rendering decisions in LocalWorld.
Before touching any rendering code, read the relevant section here first.

Rules:
- **Every new D3D11 term, API, or concept introduced into PropRenderer must have an entry here.**
- **Before writing or changing a shader, read the HLSL sections on cbuffer layout, mul() convention, and SV_ semantics.**
- **Before changing any hook logic, read the vtable hook re-entrancy and AMD quirks sections.**
- When a crash or rendering bug is encountered, check the relevant section here before guessing.
- If research reveals a new constraint or gotcha, add it here immediately.
- This document is NOT optional context — it is a hard requirement for safe rendering code.

---

## 1. OMSetRenderTargets — ID3D11DeviceContext vtable[33]

**What it is:** Sets the render target views (color output surfaces) and an optional depth-stencil view for subsequent draw calls.

**Signature:**
```c++
void OMSetRenderTargets(
    UINT NumViews,
    ID3D11RenderTargetView *const *ppRenderTargetViews,  // array of RTVs (can be NULL entries)
    ID3D11DepthStencilView *pDepthStencilView             // NULL to unbind depth
);
```

**Key facts:**
- D3D11 AddRefs the input RTVs and DSV when binding; Releases them when replaced.
- Passing `pDepthStencilView = NULL` unbinds depth testing for subsequent draws (used by UI passes).
- The game transitions from 3D scene (DSV bound) → UI (no DSV) exactly once per frame.
- **Vtable slot 33** on the immediate context. This is the hook point for LocalWorld's scene injection.

**CRITICAL — AMD RDNA4 crash rule:**
Making ANY `DrawIndexed` or other draw call from within the OMSetRenderTargets hook BEFORE calling `Original()` crashes AMD RDNA4 (`amdxx64.dll`). The driver's internal state machine expects OMSetRenderTargets to complete before the next draw command.

**REQUIRED pattern for LocalWorld:**
```csharp
// 1. Save state
// 2. Call _hook.Original(...) FIRST
// 3. THEN call InjectRender() which re-binds saved RTV+DSV explicitly
```

---

## 2. ID3D11RenderTargetView (RTV)

**What it is:** A view into a texture that D3D11 can render into. Created from a `ID3D11Texture2D`.

**Key facts:**
- The game's scene color RTV is the main back-buffer or an intermediate HDR buffer.
- LocalWorld saves the RTV pointer (as `nint`) when `OMSetRenderTargets` is called with a DSV.
- Re-binding saved RTV: `_hook.Original(_ctxPtr, 1, &sceneRtv, sceneDsv)` — bypasses our hook, safe.
- Raw nint pointer can be used as COM pointer directly. Do NOT call Release on pointers we don't own.

---

## 3. ID3D11DepthStencilView (DSV)

**What it is:** A view into a depth/stencil texture. Enables depth testing (Z-buffering) during draws.

**Key facts:**
- Bound alongside an RTV during 3D scene rendering.
- Unbound (set to NULL) for UI rendering — this is LocalWorld's injection trigger.
- LocalWorld saves the DSV pointer during the scene pass and re-binds it before drawing props.
- Props drawn with the scene DSV get correct depth occlusion (hidden behind walls/terrain).
- DSV may be MSAA (multisampled). Our depth stencil state must be compatible.

---

## 4. OMSetDepthStencilState / ID3D11DepthStencilState

**What it is:** Sets depth and stencil testing behavior.

**LocalWorld config:**
```csharp
new DepthStencilDescription {
    DepthEnable    = true,
    DepthWriteMask = DepthWriteMask.All,
    DepthFunc      = ComparisonFunction.Greater,  // FFXIV uses reversed-Z — see §28
    StencilEnable  = false,
}
```

**Key facts:**
- `DepthFunc.Greater` = reversed-Z test (closer pixels have LARGER depth values — see §28).
- `DepthWriteMask.All` = writes Z-value for passed fragments (props occlude each other).
- **Must null-restore after injection:** `_ctx.OMSetDepthStencilState(null, 0)` restores D3D11 defaults.
- Clear the owned depth buffer to **0.0f** (= far in reversed-Z), not 1.0f.
- **DO NOT use `ComparisonFunction.Less` with FFXIV's VP matrix** — farther geometry will overwrite closer geometry, producing the symptom "legs visible through body".

---

## 5. OMSetBlendState / ID3D11BlendState

**What it is:** Controls alpha blending between drawn pixels and the existing render target.

**LocalWorld config:**
```csharp
BlendEnable = false,
RenderTargetWriteMask = ColorWriteEnable.All
```

**Key facts:**
- Blend disabled = opaque props (correct for solid geometry).
- **Must restore after injection:** `_ctx.OMSetBlendState(null, null, 0xFFFFFFFF)`.
- `SampleMask = 0xFFFFFFFF` = all MSAA samples write (full coverage).

---

## 6. RSSetState / ID3D11RasterizerState

**What it is:** Controls triangle rasterization — culling, fill mode, depth bias, scissor, etc.

**LocalWorld config:**
```csharp
new RasterizerDescription {
    FillMode              = FillMode.Solid,
    CullMode              = CullMode.Back,
    FrontCounterClockwise = true,   // FFXIV uses CCW front faces
    DepthClipEnable       = true,
}
```

**Key facts:**
- `FrontCounterClockwise = true` matches FFXIV's coordinate system (right-handed, CCW winding).
- **Must restore after injection:** `_ctx.RSSetState(null)`.
- **CRITICAL — FFXIV UI pass has scissoring enabled.** If scissoring is inherited when you inject, your world-space props will be clipped to the UI scissor rectangle and may be invisible or partially cut off. Always set your own rasterizer state with `ScissorEnable = false` explicitly.

---

## 7. IASetVertexBuffer / IASetIndexBuffer / IASetInputLayout / IASetPrimitiveTopology

**Vertex buffer binding:**
```csharp
_ctx.IASetVertexBuffer(slot: 0, buffer: mesh.Vb, stride: 32, offset: 0);
```
- Stride = bytes per vertex = 8 floats × 4 bytes = **32**.
- Offset = byte offset into buffer start = 0 for full buffer.

**Index buffer binding:**
```csharp
_ctx.IASetIndexBuffer(buffer: mesh.Ib, Format.R16_UInt, offset: 0);
```
- `Format.R16_UInt` = 16-bit unsigned indices (`ushort` in C#).
- Matches WorldMeshLoader which outputs `ushort[]`.

**Input layout:**
Declares the vertex format to the GPU. Must match the HLSL vertex shader `VI` struct AND the actual buffer layout:
- POSITION: float3, offset 0
- NORMAL: float3, offset 12
- TEXCOORD0: float2, offset 24

**Topology:** `PrimitiveTopology.TriangleList` — every 3 indices = 1 triangle.

**Must restore after injection:**
```csharp
_ctx.IASetVertexBuffer(0, null, 0, 0);
_ctx.IASetIndexBuffer(null, Format.R16_UInt, 0);
_ctx.IASetInputLayout(null);
```

---

## 8. VSSetShader / PSSetShader / VSSetConstantBuffers

**Shader binding:**
```csharp
_ctx.VSSetShader(_vs, []);   // empty array = no class instances (standard for HLSL SM5)
_ctx.PSSetShader(_ps, []);
```

**Constant buffer binding:**
```csharp
_ctx.VSSetConstantBuffers(slot: 0, [_cb]);
```
- Slot 0 = `register(b0)` in HLSL.
- Must restore: `_ctx.VSSetConstantBuffers(0, new ID3D11Buffer?[1])`.

---

## 9. DrawIndexed

**Signature:** `DrawIndexed(indexCount, startIndexLocation, baseVertexLocation)`

**LocalWorld call:**
```csharp
_ctx.DrawIndexed((uint)mesh.IndexCount, 0, 0);
```

**Key facts:**
- `IndexCount` = total number of indices (triangles × 3).
- `StartIndexLocation = 0` = read from beginning of index buffer.
- `BaseVertexLocation = 0` = no vertex offset.
- **This is the call that AMD RDNA4 crashes on if called before OMSetRenderTargets Original().**
- Validate: `mesh.IndexCount > 0`, `mesh.Vb != null`, `mesh.Ib != null`.

---

## 10. Map / Unmap (ID3D11DeviceContext)

**What it is:** CPU access to a GPU buffer. `Map` locks and returns a CPU pointer; `Unmap` unlocks.

**LocalWorld usage (per-prop constant buffer update):**
```csharp
var mapped = _ctx.Map(_cb!, 0, MapMode.WriteDiscard, MapFlags.None);
if (mapped.DataPointer != 0)
{
    *(CbProp*)mapped.DataPointer = cb;
    _ctx.Unmap(_cb!, 0);
}
else { _ctx.Unmap(_cb!, 0); /* skip this prop */ }
```

**Key facts:**
- `MapMode.WriteDiscard` = discard old contents, write new (fastest for per-frame updates).
- Always call `Unmap` even if DataPointer is 0 or you decide to skip.
- **NEVER call `Unmap` if `Map` returned a failure HRESULT** — the resource was never locked.
- Buffer must be created with `Usage = ResourceUsage.Dynamic` and `CPUAccessFlags = CpuAccessFlags.Write`.
- `DataPointer` should never be 0 for a valid dynamic buffer but is guarded anyway.

**CRITICAL — Write-Combine Memory Warning:**
The memory pointer returned by Map is `PAGE_WRITECOMBINE`. Reads from it are catastrophically slow.
Even `*ptr = 0` can compile to an `AND` instruction (read-modify-write) on x86. NEVER use compound
operators (`+=`, `|=`, `&=`) on mapped memory. Use `memcpy` / `Unsafe.CopyBlock` / `Marshal.StructureToPtr`
— these generate pure sequential writes. Always write your struct to a local variable first, then copy.

---

## 11. ID3D11Buffer (VB, IB, CB)

**Three buffer types used:**

| Type | Usage | BindFlags | CPUAccess | Notes |
|------|-------|-----------|-----------|-------|
| Vertex Buffer | Immutable | VertexBuffer | None | Uploaded once, read-only on GPU |
| Index Buffer | Immutable | IndexBuffer | None | Uploaded once, read-only on GPU |
| Constant Buffer | Dynamic | ConstantBuffer | Write | Updated per-prop per-frame via Map/Unmap |

**Constant buffer size:** Must be multiple of 16 bytes. `CbProp` = 2× Matrix4x4 = 128 bytes ✓.

**Vertex buffer stride:** `verts.Length * 4` bytes (`float` = 4 bytes).
**Index buffer size:** `indices.Length * 2` bytes (`ushort` = 2 bytes).

---

## 12. D3D11 ImmediateContext vs DeferredContext

**ImmediateContext:** Single-threaded, executes commands immediately on the GPU.
- Only one ImmediateContext per device.
- All LocalWorld rendering uses the ImmediateContext.
- **Not thread-safe.** All D3D11 calls must be on the render thread (which our hook is on).

**DeferredContext:** Records commands into a command list for later replay.
- Would allow recording on a background thread, replay on render thread.
- Not currently used by LocalWorld (adds complexity, not needed yet).

---

## 13. D3D11 COM Object Lifecycle (SharpGen/Vortice)

**The pattern:**
```csharp
// Wrapping an existing COM ptr (game's device):
_dev = new ID3D11Device(devPtr);
_dev.AddRef();   // take our own reference
// ...
_dev.Dispose();  // calls Release() + GC.SuppressFinalize — correct cleanup
```

**CRITICAL rules:**
- Never use `Release()` alone — it decrements COM refcount but does NOT suppress the GC finalizer.
  The finalizer will run later and call Release again, crashing with NullReferenceException.
- Always use `Dispose()` — it calls Release AND calls `GC.SuppressFinalize(this)`.
- `ImmediateContext` property creates a new AddRef'd wrapper every call — must Dispose.
- For temporary wrappers from raw pointers (e.g. `new ID3D11RenderTargetView(ptr)`): call
  `AddRef()` first if you plan to Dispose later; OR do not Dispose if just passing to a D3D function.
- Compiler shader blobs: in newer Vortice, `Compiler.Compile` returns `ReadOnlyMemory<byte>` (managed),
  NOT a COM Blob — no disposal needed.

---

## 14. HLSL cbuffer Layout (Column-Major vs Row-Major)

**D3D11 default:** HLSL packs `float4x4` in cbuffers **column-major** (each column packed into a float4).

**System.Numerics.Matrix4x4:** **Row-major** internally.

**REQUIRED: Transpose before upload:**
```csharp
Wvp   = Matrix4x4.Transpose(world * vp),   // row-major WVP → column-major for HLSL
World = Matrix4x4.Transpose(world),          // row-major world → column-major for HLSL
```

**cbuffer struct must be 16-byte aligned:**
```csharp
[StructLayout(LayoutKind.Sequential)]
struct CbProp {
    public Matrix4x4 Wvp;    // 64 bytes
    public Matrix4x4 World;  // 64 bytes
}  // total = 128 bytes — multiple of 16 ✓
```

---

## 15. mul() in HLSL — Row vs Column Vector Convention

**D3D11 standard (what LocalWorld uses):**
```hlsl
o.pos = mul(float4(v.pos, 1.0f), Wvp);  // row-vector × column-major matrix
```
This is equivalent to: `result = v × Wvp_colmaj = v × Transpose(Wvp_rowmaj)`

**With our upload (which transposes):**
- C# computes `wvp_rowmaj = world * vp`
- Uploads as `Transpose(wvp_rowmaj)` = `wvp_colmaj`
- HLSL: `mul(v, wvp_colmaj)` = correct transformed position ✓

**Normal transform — AMD RDNA4 safe version:**
```hlsl
// NEVER use: o.wn = normalize(mul(v.norm, (float3x3)World));
// AMD RDNA4 shader compiler crashes on (float3x3) cast from float4x4.
// USE explicit dot products instead:
o.wn = normalize(float3(
    dot(v.norm, float3(World[0].x, World[1].x, World[2].x)),
    dot(v.norm, float3(World[0].y, World[1].y, World[2].y)),
    dot(v.norm, float3(World[0].z, World[1].z, World[2].z))
));
```

---

## 16. D3D11 Vtable Hook Re-Entrancy

**The problem:** Making D3D11 calls from inside a D3D11 vtable hook can cause the driver's internal
state machine to enter an invalid state, especially on AMD RDNA4.

**Specifically for OMSetRenderTargets (vtable[33]):**
- AMD's driver tracks render target state transitions internally.
- If `DrawIndexed` is called BEFORE `Original()` (the real OMSetRenderTargets) completes, AMD
  treats this as a draw while a render target bind is "in flight" — driver crashes.
- Intel and NVIDIA are more tolerant of this, but AMD RDNA4 is strict.

**LocalWorld's solution:**
```csharp
// In OMSetRTDetour:
_hook?.Original(ctx, numViews, ppRTVs, pDSV);  // FIRST: complete the OMSetRenderTargets
if (shouldInject)
    InjectRender();  // THEN: re-bind saved targets + draw
```

**Calling Original() from InjectRender for target binding:**
```csharp
_hook.Original(_ctxPtr, 1, &sceneRtv, sceneDsv);  // re-bind scene targets
// ... draw ...
_hook.Original(_ctxPtr, 1, &postRtv, 0);           // restore post-inject targets
```
Using `_hook.Original` directly bypasses our hook entirely — no re-entrancy risk.

---

## 17. AMD RDNA4 Driver Quirks with D3D11

**AMD driver architecture note (as of driver 25.10.2+):**
AMD introduced **separate driver paths** for RDNA1/2 (RX 5000/6000) vs RDNA3/4 (RX 7000/9000).
The RDNA3/4 path is newer and has had more regressions in the D3D11 hook interaction layer.
AMD's own Radeon Overlay (itself a D3D11 hook) has documented instability on these GPUs in 2025–2026.
If a user reports crashes on RX 7000/9000 but not on NVIDIA or older AMD, suspect the RDNA3/4 driver path.

**Known issues encountered in LocalWorld development:**

1. **`(float3x3)` cast crash:** `mul(v.norm, (float3x3)World)` causes AMD RDNA4's shader JIT
   compiler (`amdxx64.dll`) to crash in its Boost serialization layer when the shader first executes.
   **Fix:** Use explicit dot products (see §15).

2. **DrawIndexed before OMSetRenderTargets Original:** Calling DrawIndexed from inside
   OMSetRenderTargets hook before calling Original() crashes AMD RDNA4 driver.
   **Fix:** Always call Original() first, then inject (see §16).

3. **SharpGen GC finalizer crash:** Using `Release()` instead of `Dispose()` on Vortice COM wrappers
   leaves the GC finalizer active. If the game's D3D device shuts down before GC runs, the finalizer
   calls Release on a dead COM pointer → `NullReferenceException` in `DisposeBase.Finalize()` → process death.
   **Fix:** Always use `Dispose()` (see §13).

4. **State leak after injection:** Not restoring RS/DS/Blend/CB0 after our draw passes garbage state
   to the next D3D11 draw (AMD validates this more strictly than NVIDIA).
   **Fix:** Always null-restore all state in finally block.

5. **MSAA RTV/DSV mismatch crash (`amdxx64.dll+5EABB`):** Binding the game's scene DSV (MSAA)
   alongside the non-MSAA back buffer RTV causes AMD RDNA4's shader JIT to crash at the first
   `DrawIndexed`. Crash address `5EABB` is the same address as the `(float3x3)` cast crash — both
   are failures inside AMD's Boost serialization layer during lazy ISA finalization.
   NVIDIA and Intel are lenient about MSAA mismatches; AMD RDNA4 is not.
   **Fix:** Never bind the game's DSV with our RTV. See §27 for the full rule and correct depth strategy.

---

## 18. IDXGISwapChain::Present Hook as Alternative Injection Point

**What it is:** The SwapChain Present call happens at the very end of each frame, after all scene and
UI rendering is complete, immediately before the frame is displayed.

**Pros:**
- AMD driver does NOT crash when DrawIndexed is called inside a Present hook.
- Present is a natural post-processing injection point.

**Cons:**
- By Present time, the scene depth buffer content may have been overwritten by UI rendering.
  Props would not have correct depth occlusion.
- Must save/restore the full RTV state.
- Dalamud already hooks Present for ImGui — a second hook should be safe but adds complexity.

**Vtable slot:** IDXGISwapChain::Present = vtable[8].

**LocalWorld currently uses the ImGui background draw list callback** (fires inside Dalamud's Present
hook chain) as its injection point. The OMSetRenderTargets hook is retained only for scene-pass
detection (capturing `_sceneCaptureDone` and the frame's DSV pointer as a sentinel).

**CONFIRMED: The Present/ImGui-callback context is safe for `DrawIndexed` on AMD RDNA4.**
The crash was NOT caused by calling DrawIndexed in this context — it was caused by the MSAA
mismatch when binding the scene DSV alongside the back buffer RTV (see §27).

---

## 19. SV_Position / SV_Target HLSL Semantics

**SV_Position:** System-value semantic for vertex shader output position.
- Must be `float4` in the `SV_Position` output.
- W component is used for perspective division by the rasterizer.
- Clip-space coordinates: X/W ∈ [-1, 1], Y/W ∈ [-1, 1] (D3D convention Y-up), Z/W ∈ [0, 1].

**SV_Target:** Pixel shader output to the bound render target.
- `float4 main(...) : SV_Target` = write to RTV slot 0.
- Output is in the RTV's format space (typically linear or gamma, depending on the RTV format).

**Vertex shader output / Pixel shader input matching:**
- Semantics must match exactly between VS output and PS input structs.
- LocalWorld uses `TEXCOORD0` to pass world normals from VS to PS.

---

## 20. InputClassification.PerVertexData and Input Layout Stride/Offset

**Input layout declares per-element format to the GPU:**
```csharp
new InputElementDescription("POSITION", 0, Format.R32G32B32_Float,    0,  0, PerVertexData, 0),
new InputElementDescription("NORMAL",   0, Format.R32G32B32_Float,   12,  0, PerVertexData, 0),
new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float,      24,  0, PerVertexData, 0),
//                           semantic  idx  format                 byteOffset slot  class     stepRate
```

**Key facts:**
- `PerVertexData` = advance one element per vertex (vs. PerInstanceData for instancing).
- `stepRate = 0` required for PerVertexData.
- `byteOffset` must match exact byte position within the vertex struct.
- LocalWorld vertex layout: pos(0-11) + normal(12-23) + uv(24-31) = **32 bytes/vertex**.
- **Stride in IASetVertexBuffer must equal the total vertex size (32).**

---

## 21. Format.R16_UInt for Index Buffers

- `R16_UInt` = 16-bit unsigned integer per index.
- Supports up to 65535 unique vertices per draw call.
- LocalWorld uses `ushort[]` indices from WorldMeshLoader — matches this format.
- If a mesh needs > 65535 vertices, switch to `Format.R32_UInt` with `uint[]` indices.

---

## 22. ResourceUsage.Immutable vs Dynamic, CpuAccessFlags.Write

| Usage | CPU Write | CPU Read | Best For |
|-------|-----------|----------|---------|
| Immutable | Init only | No | Vertex/Index buffers that never change |
| Default | Via UpdateSubresource | No | Buffers updated occasionally |
| Dynamic | Via Map/WriteDiscard | No | Per-frame constant buffers |
| Staging | Yes | Yes | CPU readback only |

**LocalWorld:**
- VB/IB: `Immutable` (mesh geometry never changes after upload).
- CB: `Dynamic` + `CpuAccessFlags.Write` (updated every frame with new WVP matrix).

---

## 23. DepthWriteMask.All / ComparisonFunction.Greater (Reversed-Z)

**DepthWriteMask.All:** Write depth values to the DSV for passing fragments.
**ComparisonFunction.Greater:** Fragment passes depth test if its Z is GREATER than stored Z.

**Why Greater (not Less):** FFXIV uses reversed-Z depth buffering. See §28 for full explanation.
- Clear owned depth buffer to 0.0f (= far).
- Closer fragments have LARGER depth values → pass Greater test → write their depth.
- Farther fragments have SMALLER depth values → fail Greater test → discarded.
- Using `Less` with reversed-Z produces **backwards occlusion** — farther geometry overwrites closer.

---

## 24. MapMode.WriteDiscard

**What it does:** Discards the entire buffer contents and returns a fresh pointer for writing.

**Why use it (not WriteNoOverwrite or default Map):**
- The GPU may still be reading the previous frame's CB data.
- WriteDiscard tells D3D11 to give us a new memory region while the GPU finishes the old one.
- This avoids GPU stalls (pipeline flush wait).
- Only valid for `Dynamic` buffers.
- Correct for constant buffers that are completely overwritten every frame.

---

## 25. MappedSubresource.DataPointer Null Safety

**MappedSubresource** is a struct returned by `_ctx.Map(...)`.

**DataPointer:** `nint` — raw pointer to CPU-accessible GPU memory.

**Can DataPointer be zero?**
- Theoretically NO for a valid dynamic buffer Map call.
- Vortice throws `SharpGenException` (HRESULT failure) if Map fails, so DataPointer=0 means Map
  returned success but D3D11 gave a null pointer (shouldn't happen, but guard anyway).
- If DataPointer IS 0 and we write `*(CbProp*)0 = cb`, that's an access violation → game crash.

**LocalWorld guard:**
```csharp
var mapped = _ctx.Map(_cb!, 0, MapMode.WriteDiscard, MapFlags.None);
if (mapped.DataPointer != 0)
{
    *(CbProp*)mapped.DataPointer = cb;
    _ctx.Unmap(_cb!, 0);
}
else { _ctx.Unmap(_cb!, 0); continue; }  // always Unmap, even on failure
```

---

## 26. State Save/Restore Checklist for OMSetRenderTargets Injection

Every state modified inside a hook detour MUST be restored after drawing or the game's subsequent draw calls inherit your state. This table covers everything LocalWorld touches or should touch:

| State | Save API | Restore API | Notes |
|-------|----------|-------------|-------|
| Render targets + DSV | `OMGetRenderTargets` | `OMSetRenderTargets` | Increments refcount — Dispose after restoring |
| Blend state | `OMGetBlendState` | `OMSetBlendState` | Pass null to reset to default |
| Depth-stencil state | `OMGetDepthStencilState` | `OMSetDepthStencilState` | Save stencil ref value too |
| Vertex shader | `VSGetShader` | `VSSetShader` | |
| Pixel shader | `PSGetShader` | `PSSetShader` | |
| VS constant buffers | `VSGetConstantBuffers` | `VSSetConstantBuffers` | Slot 0 at minimum |
| Vertex buffer | `IAGetVertexBuffers` | `IASetVertexBuffers` | Stride + offset too |
| Index buffer | `IAGetIndexBuffer` | `IASetIndexBuffer` | |
| Input layout | `IAGetInputLayout` | `IASetInputLayout` | |
| Primitive topology | `IAGetPrimitiveTopology` | `IASetPrimitiveTopology` | |
| Rasterizer state | `RSGetState` | `RSSetState` | |
| Viewports | `RSGetViewports` | `RSSetViewports` | May differ if game uses multiple |
| Scissor rects | `RSGetScissorRects` | `RSSetScissorRects` | FFXIV UI pass has scissor enabled |

**LocalWorld currently:** Restores by nulling everything out rather than saving/restoring game state.
This works at the scene→UI boundary because the game rebuilds its complete UI pipeline immediately after.
If injection is ever moved to a different pass, full save/restore will be required.

---

## 27. MSAA RTV/DSV Mismatch — The AMD RDNA4 Depth Occlusion Problem

**The problem in full:**

FFXIV renders its 3D scene into an MSAA framebuffer (typically 4× or 8× MSAA).
The depth buffer (`ID3D11DepthStencilView`) captured by LocalWorld's OMSetRenderTargets hook
is therefore an MSAA-sampled DSV.

The back buffer (swap chain surface, the final RTV that ImGui renders into) is **non-MSAA** —
FFXIV tone-maps and resolves its HDR MSAA scene down to LDR before Present.

**D3D11 rule:** An RTV and DSV bound together via `OMSetRenderTargets` must have matching
sample counts. Binding a non-MSAA RTV with an MSAA DSV is invalid. AMD RDNA4 enforces this at
JIT-compile time — the driver tries to finalize ISA for the (shader × pipeline state) combination
at the first `DrawIndexed`, hits a Boost serialization assertion in `amdxx64.dll`, and crashes at
offset `+5EABB`. NVIDIA and Intel tolerate the mismatch silently.

**Why it was misidentified for so long:**
Every crash at `amdxx64.dll+5EABB` was blamed on the shader code, leading to multiple rounds
of HLSL rewrites that didn't help. The shader was never the problem. The crash address is a
fixed point in AMD's JIT infrastructure that can be reached by several different triggers —
`(float3x3)` casts, mismatch pipeline state, and likely others yet unknown.

**CRITICAL RULE — do not violate:**
> **Never bind the game's captured DSV alongside any RTV we own.**
> The game's DSV is MSAA. Our RTVs (back buffer, any texture we create) are non-MSAA.
> The combination is invalid on AMD RDNA4 and will crash.

**How to achieve depth occlusion correctly (future work, tracked in ISSUES.md):**

Option A — Own depth buffer (recommended):
- Query the swap chain back buffer size via `IDXGISwapChain::GetDesc`.
- Create a `ID3D11Texture2D` with `Format.D32_Float`, same W×H, **SampleCount=1** (non-MSAA).
- Create a `ID3D11DepthStencilView` from it.
- Populate it each frame by reading resolved depth from the game (if an SRV-accessible depth
  buffer is available from FFXIV's render graph) or accept approximate depth from a prior pass.
- Bind our own depth buffer (non-MSAA) with the non-MSAA back buffer RTV → no mismatch.

Option B — No depth occlusion (current):
- Draw with `DepthEnable = false`, no DSV bound.
- Props render on top of all geometry. Acceptable for initial release.

Option C — Depth from SRV (complex):
- If FFXIV exposes a resolved (non-MSAA) depth texture anywhere in its pipeline, acquire an
  SRV to it and reconstruct depth in the pixel shader. No DSV binding required.
- Requires reverse-engineering FFXIV's texture resource table. Not worth pursuing yet.

**Current status (2026-04-12):** Game-world depth occlusion is **ACTIVE**. See §29 for the full implementation. Props are correctly occluded by terrain, walls, and world objects. No MSAA depth resolve needed — FFXIV's scene depth buffer is non-MSAA (on the test system, D24_UNorm_S8_UInt, 2560×1440) and has BIND_SHADER_RESOURCE set (confirmed via HBAO+/GFSDK_SSAO in the FFXIV binary).

---

## 28. FFXIV Uses Reversed-Z Depth Buffering

**What reversed-Z is:**
Standard D3D11 depth: near plane → 0.0, far plane → 1.0. Clear to 1.0 (far). DepthFunc = Less.
Reversed-Z: near plane → 1.0, far plane → 0.0. Clear to 0.0 (far). DepthFunc = Greater.

**Why FFXIV uses it:** Reversed-Z gives far superior depth precision for large open-world scenes.
Standard depth concentrates float precision near the far plane (where you need it least). Reversed-Z
exploits IEEE 754 float's density near zero — the far plane maps to 0.0 where float has the most
bits, giving more precision everywhere in the scene.

**How it was discovered:** After the overlay approach was working, props drew correctly overall but
had wrong internal occlusion — the legs of a creature model were visible through the body. This
persisted regardless of `CullMode` setting, ruling out winding/culling as the cause. The symptom
(farther geometry overwriting closer) is exactly what happens when `DepthFunc = Less` is used with
reversed-Z depth values: a fragment further from the camera has a smaller depth value and passes
`Less` against the closer fragment's larger depth value.

**Confirmed fix:** `DepthFunc = ComparisonFunction.Greater`, clear owned depth buffer to 0.0f.
After this fix, the bug model's body correctly occluded its legs from all camera angles.

**Rules for LocalWorld:**
- Always clear owned depth buffer to **0.0f** (not 1.0f).
- Always use `ComparisonFunction.Greater` (not Less) for the depth stencil state.
- Depth comparison rule: `if (gameDepth > p.pos.z) discard;` — game geometry closer (reversed-Z)
  means gameDepth is larger. Discard the prop pixel so the game geometry shows through.

---

## 29. Game-World Depth Occlusion via Captured Scene DSV SRV

**Goal:** Sample the game's scene depth buffer in the prop pixel shader to discard pixels that are
behind world geometry (terrain, walls, objects).

**Why it works:** FFXIV embeds HBAO+/GFSDK_SSAO (confirmed in the FFXIV binary decompile at
`ClaudeFFXIVDecompile/systems/rendering/README.md`). GFSDK_SSAO requires depth as
`ID3D11ShaderResourceView*`, which means FFXIV's scene depth texture has `BIND_SHADER_RESOURCE`
set. This is what enables wrapping it as an SRV without creating a separate copy.

**Implementation (PropRenderer.cs):**

1. **Candidate collection** — During every OMSetRenderTargets call with `pDSV != 0`, add the DSV
   pointer to a fixed array `_dsvCandidates[MaxDsvCandidates=8]` (deduplicated). Reset at scene
   start. The scene pass contains many DSV calls: shadow maps (small), depth pre-pass, G-buffer.

2. **Scene→UI detection** — When OMSetRenderTargets fires with `pDSV == 0` after having seen DSVs,
   set `_sceneCaptureDone = true`. The candidate array is frozen and ready for evaluation.

3. **TryCreateGameDepthSrv()** — Called from `RenderProps()` when `_gameDepthSrv == null`. Iterates
   the candidates, calls `QueryInterface<ID3D11View>().Resource` to get the underlying texture,
   checks dimensions against the display resolution (rejects textures < half display size = shadow
   maps), then calls `CreateShaderResourceView` with the appropriate typed format.

4. **SRV persistence** — Once created, `_gameDepthSrv` is reused across frames. Invalidated when
   `_gameDepthDsvKey` is no longer in the current frame's candidate set (buffer resize detection).

5. **PS variants** — Two pixel shaders compiled:
   - `_psMsaaDepth`: samples `Texture2DMS<float>` via `.Load(int2(pos.xy), 0)` (MSAA path)
   - `_psDepth`: samples `Texture2D<float>` via `.Load(int3(pos.xy, 0))` (non-MSAA path, **active**)
   Selected at runtime based on `_gameDepthIsMsaa`.

**FFXIV depth buffer (observed, 2026-04-12, patch 7.4.x, 2560×1440 display):**
- Format: `D24_UNorm_S8_UInt` → SRV as `R24_UNorm_X8_Typeless`
- Sample count: 1 (non-MSAA)
- Resolution: 2560×1440 (matches display)
- DSV candidate index: 0 of 2 (first large candidate wins)

**Vortice API notes:**
- `ID3D11DepthStencilView` does not expose `GetResource` directly — must `QueryInterface<ID3D11View>()`
  first, then use `.Resource` property.
- `ShaderResourceViewDimension.Texture2DMultisampled` = MSAA SRV dimension (NOT `.Texture2DMS`).
- Non-MSAA SRV: `ViewDimension = Texture2D`, `Texture2D = new Texture2DShaderResourceView { MipLevels=1, MostDetailedMip=0 }`.

---

## Crash History Log

| Date | Crash | Root Cause | Fix |
|------|-------|------------|-----|
| 2026-03-23 | `SharpGen.Runtime.DisposeBase.Finalize()` NullReferenceException | `_ctx` and `_dev` disposed with `Release()` not `Dispose()` — GC finalizer ran on dead COM pointer | Changed to `Dispose()` everywhere |
| 2026-03-23 | `amdxx64.dll+5EABB` access violation | `(float3x3)World` HLSL cast triggers AMD RDNA4 shader JIT compiler bug | Replaced with explicit dot product normal transform |
| 2026-03-31 | Native crash (game killed, no .NET exception) | `DrawIndexed` called inside OMSetRenderTargets hook BEFORE `Original()` — AMD RDNA4 driver state machine violation | Restructured: call `Original()` first, then re-bind saved targets and draw |
| 2026-04-12 | `amdxx64.dll+5EABB` at first `DrawIndexed` after prop placed | MSAA DSV (game scene depth, MSAA) bound with non-MSAA back buffer RTV — invalid D3D11 combination, AMD JIT crashes at ISA finalization. Previously misattributed to draw-call context (OMSetRT hook vs Present hook) — those were all red herrings. | Removed DSV binding entirely from draw callback. Draw with `DepthEnable=false`, no DSV. See §27 for correct depth approach. — **This was still crashing (back buffer format also incompatible). See next row.** |
| 2026-04-12 | `amdxx64.dll+5EABB` instantly on first draw after prop placed, even without DSV | Back buffer RTV format itself (unknown BGRA8/HDR format) incompatible with our shader on AMD RDNA4. Drawing into ANY game-owned surface crashes the JIT. | **Complete PropRenderer rewrite to overlay approach** — draw into owned R8G8B8A8_UNorm + D32_Float textures, display via `AddImage`. Never touch game's RTV or DSV. Confirmed no-crash in-game on AMD RDNA4, 2026-04-12. |
| 2026-04-12 | Wrong self-occlusion on prop model (legs visible through body, no crash) | `DepthFunc = Less` used with FFXIV's reversed-Z VP matrix. In reversed-Z, closer fragments have larger depth values; Less comparison lets farther geometry overwrite closer. | Changed to `DepthFunc = Greater`, clear depth buffer to 0.0f. Self-occlusion now correct. |
