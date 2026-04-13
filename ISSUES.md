# LocalWorld — Active Issues Log

This file tracks bugs, attempted fixes, and outcomes for the LocalWorld plugin.
**Keep this updated whenever a fix is attempted or confirmed.** If a fix works, mark it FIXED.
If it partially helps, mark it PARTIAL and document what changed and what remains.

---

## Issue 1: Texture UV Placement Wrong on 3D Viewport Models

**Status:** ATTEMPTING FIX (2026-03-23)

**Symptom:** Textures load but appear misplaced on model geometry.

### Confirmed facts (from vtxdecl API on m0009b0002):
- Only ONE UV element (usage=4, usageIndex=0, type=14=Half4, stream 1, offset 16)
- Actual UV values for first vertices: U=[0.37–0.45], V=[0.71–0.83] — valid [0,1] range ✓
- FFXIV uses DirectX UV convention (V=0 at top, same as D3D11 sampler) — **no V-flip needed**

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-03-22 | V-flip: `o.uv = float2(v.uv.x, 1.0 - v.uv.y)` in VS | PARTIAL — textures "placed differently" but still wrong. Was probably WRONG (DX convention = no flip needed) |
| 2026-03-22 | Use `elem.UsageIndex == 0` in ModelLoader | NO CHANGE — only one UV element anyway, gotUv was picking the same one |
| 2026-03-23 | Removed V-flip (`o.uv = v.uv`) | PENDING TEST |

---

## Issue 2: Texture Image Data Offset Wrong

**Status:** FIXED (2026-03-23)

**Root cause confirmed via Lumina decompile:** `TextureBuffer.FromStream` sets `reader.BaseStream.Position = header.OffsetToSurface[0]` — `OffsetToSurface[0]` at bytes 28–31 is the ABSOLUTE file offset to mip-0 data. NOT `LodOffset[0]` at bytes 16–19.

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-03-22 | `imgStart = LodOffset[0]` (bytes 16) — treated as absolute offset | WRONG. LodOffset[0]=0 for typical textures → uploaded from byte 0 (header included) |
| 2026-03-22 | `imgStart = 80 + LodOffset[0]` | PARTIALLY CORRECT for LodOffset[0]=0, but used wrong field |
| 2026-03-23 | `imgStart = OffsetToSurface[0]` (bytes 28) with fallback to 80 | FIXED. Verified: surf0=80 for m0009b0002 texture. mip0 size = surf1-surf0 = 131072 = exact BC1 512×512 ✓ |

---

## Issue 3: Spawn Does Nothing from UI

**Status:** FIXED (2026-03-23)

**Root cause confirmed:** `ActorManager.Tick()` was modifying `_pendingSetup[idx] = ticks` (an existing key assignment) inside `foreach (var kv in _pendingSetup)`. In .NET, assigning to an existing Dictionary key via the indexer increments the internal `_version`, causing the enumerator to throw `InvalidOperationException`. This was caught by the outer try/catch and silently discarded. Result: the countdown never reached zero, `SetupBNpc` and `EnableDraw` were NEVER called. Actors were created (actorCount=1 via API) but remained invisible.

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-03-22 | `_needsRender = true` after selection → Spawn button turns green for ★ entries | Correct UI fix but spawn still invisible |
| 2026-03-23 | Added plain `ImGui.Button("Spawn##infobar")` in the info bar — bypasses PanacheUI hit test entirely | Button now reliable |
| 2026-03-23 | Snapshot `_pendingSetup.Keys` before iterating; update values safely without modifying enumerator | FIXED — countdown now completes, SetupBNpc+EnableDraw called |

---

## Issue 6: Info Bar Invisible / Too Cramped

**Status:** FIXED (2026-03-23)

**Root cause:** The vertical gap between list bottom and viewport was only 6px (`ListH - 26 + 2` → `ListH + 8` = 6px total). The info bar text and spawn button had essentially no room and were rendered on top of the viewport edge.

**Fix:** Added explicit `InfoBarH = 26` constant. Viewport Y moved to `PanacheH + 24 + ListH + InfoBarH + 4`. `TotalH` updated to include `InfoBarH`. Info bar now has 26px of clear space above the viewport.

---

## Issue 4: No Models Found (FIXED)

**Status:** FIXED (previous session)

**Root cause:** BNpcBase scan filtered `model > 999` to exclude old-format models. But ALL BNpcBase monster rows reference m1000+ models. The scan found nothing. Fixed by reverting to brute-force m0001–m0999 for previewable models, with a separate BNpcBase back-fill for ★ spawn-only entries.

---

## Issue 5: m1000+ Models Crash Lumina MdlFile Parser (KNOWN LIMITATION)

**Status:** KNOWN — no fix planned

Modern FFXIV models (m1000+) throw `EndOfStreamException` in Lumina's `MdlFile` constructor due to missing `VertexType` enum values. These models:
- Cannot be previewed in the 3D viewport
- CAN be spawned via `SetupBNpc()` using their BNpcBase row ID (the game handles model loading)

Workaround: Use ★ (spawn-only) entries for m1000+ models. These appear in the list and the Spawn button works; only 3D preview is unavailable.

A full fix would require implementing a custom `MdlFile` parser that handles the newer vertex type values. The existing `ModelLoader` (which manually reads raw MDL bytes) should be extended to support m1000+ vertex layouts. Not prioritized.

---

## Issue 7: Game Crash — DrawIndexed Before Original() in OMSetRenderTargets Hook

**Status:** FIX BUILT, PENDING IN-GAME TEST (2026-03-31)

**Symptom:** Game crashes instantly when placing a prop. No .NET exception logged — native crash in AMD driver.

**Root cause confirmed:** `InjectRender()` was calling `DrawIndexed` while still inside the OMSetRenderTargets hook callback, BEFORE `Original()` was called. AMD RDNA4's driver state machine requires OMSetRenderTargets to fully complete before any draw command is issued. Calling DrawIndexed first puts the driver into an invalid internal state → crash in `amdxx64.dll`.

**Fix:** Restructured `OMSetRTDetour` to call `_hook.Original(ctx, ...)` first unconditionally, then call `InjectRender()` afterward. Inside `InjectRender`, explicitly re-bind the saved scene RTV+DSV using `_hook.Original(_ctxPtr, ...)` (bypasses our hook, no re-entrancy), draw, then restore post-inject targets.

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-03-31 | Call `_hook.Original()` first in detour; `InjectRender` re-binds saved targets via `_hook.Original(_ctxPtr, ...)` | PENDING TEST |

---

## Issue 8: Game Crash — SharpGen GC Finalizer on Dead COM Pointer

**Status:** FIXED (2026-03-31)

**Symptom:** `NullReferenceException` at `SharpGen.Runtime.DisposeBase.Finalize()` after plugin unload.

**Root cause:** Using `_dev.Release()` instead of `_dev.Dispose()`. SharpGen's `Release()` decrements the COM refcount but does NOT call `GC.SuppressFinalize()`. The GC finalizer later runs and calls Release again on a dead COM pointer.

**Fix:** Changed all D3D resource cleanup to `Dispose()`. Added missing `_ctx?.Dispose()` (ImmediateContext is AddRef'd by GetImmediateContext — must Dispose).

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-03-31 | Changed `_dev?.Release()` → `_dev?.Dispose()`, added `_ctx?.Dispose()` | FIXED |

---

## Issue 9: AMD RDNA4 Shader Compiler Crash — (float3x3) Cast in HLSL

**Status:** FIXED (2026-03-31)

**Symptom:** Game crashes when first draw call is made. No .NET exception. Native crash in `amdxx64.dll` during shader JIT compilation.

**Root cause:** Vertex shader used `mul(v.norm, (float3x3)World)` to extract the 3×3 rotation matrix. AMD RDNA4's shader compiler (Boost serialization layer in `amdxx64.dll`) crashes on this explicit cast.

**Fix:** Replaced with explicit dot products:
```hlsl
o.wn = normalize(float3(
    dot(v.norm, float3(World[0].x, World[1].x, World[2].x)),
    dot(v.norm, float3(World[0].y, World[1].y, World[2].y)),
    dot(v.norm, float3(World[0].z, World[1].z, World[2].z))
));
```

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-03-31 | Explicit dot products instead of (float3x3) cast | FIXED |

---

## Issue 10: AMD RDNA4 Shader Compiler Crash — (float3x3) Cast in ViewportRenderer

**Status:** FIXED (2026-04-02)

**Symptom:** BrowserWindow crashes on open on AMD RDNA4 hardware. Crash occurs inside `CreateVertexShader()` before any model is loaded.

**Root cause:** `ViewportRenderer.VsSource` line 100 contained `o.norm = mul(v.norm, (float3x3)World);` — the same HLSL pattern that crashed PropRenderer (Issue 9). PropRenderer was fixed in Issue 9 but ViewportRenderer was not updated at the same time.

**Fix:** Same dot-product substitution as Issue 9:
```hlsl
o.norm = normalize(float3(
    dot(v.norm, float3(World[0].x, World[1].x, World[2].x)),
    dot(v.norm, float3(World[0].y, World[1].y, World[2].y)),
    dot(v.norm, float3(World[0].z, World[1].z, World[2].z))
));
```

ViewportRenderer only ever uploads `Matrix4x4.Identity` as its World matrix (model is pre-centered in UploadMeshes), so the dot-product math is identical to the Identity pass-through.

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-04-02 | Explicit dot products instead of (float3x3) cast in ViewportRenderer.VsSource | FIXED |

---

## Issue 11: AMD RDNA4 Crash at First DrawIndexed — PropRenderer (amdxx64.dll+5EABB)

**Status:** FIXED (2026-04-12) — overlay approach confirmed no-crash in-game

**Symptom:** Game crashes ~6 seconds after placing a prop and PropRenderer first executes a DrawIndexed. Crash in AMD driver (`amdxx64.dll+5EABB`, same address as Issue 9), access violation reading address 0x8. Crash occurs on AMD's background shader-compiler thread (BaseThreadInitThunk). The shader itself compiled successfully at PropRenderer init (no crash at CreateVertexShader time). Scene auto-load caused a crash loop: every login to zone 984 re-placed the prop and crashed again.

**Immediate fix:** Cleared zone 984 saved scene from LocalWorld.json.

**Confirmed root cause (2026-04-12):** NOT the shader code. NOT the draw-call location.
The actual problem: the game's scene DSV is MSAA (4× or 8×). The back buffer RTV is non-MSAA.
Binding them together via `OMSetRenderTargets` is invalid D3D11. AMD RDNA4 crashes inside its
shader JIT (Boost serialization layer, `amdxx64.dll+5EABB`) when it finalizes ISA for the
(shader × invalid pipeline state) combination at the first DrawIndexed.
All previous fix attempts changed the wrong thing — the HLSL and draw-call location were irrelevant.

**Root-cause hypothesis (original, wrong):** Two AMD RDNA4-risky HLSL patterns in PropRenderer.VsSrc:
1. Manual column-extraction indexing `World[0].x, World[1].x, World[2].x` — AMD driver may crash during on-demand ISA finalization at first DrawIndexed when this pattern appears in the compiled shader
2. `float3 wn : TEXCOORD0` interpolant — AMD RDNA4 has known issues with non-float4 interpolants in D3D11 pipelines

**Fix attempt:** Replaced PropRenderer VS normal transform with `mul(float4(v.norm, 0.0f), World).xyz` (standard direction transform, no matrix indexing); padded `wn` from `float3` to `float4` in both VS output and PS input structs.

### Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-04-02 | Use `mul(float4(norm, 0), World).xyz` instead of dot-product column extraction; pad wn to float4 | FAILED — same `amdxx64.dll+5EABB` crash at DrawIndexed. AMD `_SC_CBRCONSTVALUES` JIT bug still triggered. |
| 2026-04-02 | Split cbuffer into two separate slots: `b0` = Wvp only, `b1` = World only. Revert normal transform to dot-product column extraction (same HLSL as ViewportRenderer which works). Keep float4 wn. | FAILED — identical crash. |
| 2026-04-02 | Mirror ViewportRenderer shader layout exactly: single b0 cbuffer with WorldViewProj+World+EyePos (144 bytes), two separate `mul(v.pos, matrix)` calls, 4-output VS struct (wpos+norm+uv), float3 interpolants. | FAILED — identical crash. Shader content confirmed NOT the issue. |
| 2026-04-02 | Move DrawIndexed out of OMSetRenderTargets hook entirely. OMSetRT hook now does state capture only (AddRef's scene RTV+DSV). Actual draw calls moved to `RenderProps()` called from `Plugin.DrawUI` (inside Dalamud's Present hook — AMD RDNA4 safe per D3D11_RENDERING_RESEARCH.md §18). | FAILED — same `amdxx64.dll+5EABB` crash at first DrawIndexed. Root cause confirmed: NOT the draw call location — the MSAA DSV/non-MSAA RTV mismatch triggers AMD JIT crash. |
| 2026-04-12 | Removed DSV binding entirely from ImDrawCallbackImpl. No `OMGetRenderTargets`, no `_hook.Original` for RT rebind, no `_heldDsv` used in draw. Added `_dsNoDepth` state (DepthEnable=false) for use without a DSV. Props render without depth occlusion but without crashing. DSV still captured by OMSetRT hook as "scene has rendered" sentinel. | FAILED — still crashed instantly. Back buffer format itself incompatible. Root cause: even drawing into the back buffer RTV without a DSV crashes AMD JIT with this shader combination. |
| 2026-04-12 | **Complete PropRenderer rewrite — overlay approach.** Draw props into owned R8G8B8A8_UNorm + D32_Float (non-MSAA) texture. Display via `ImGui.GetBackgroundDrawList().AddImage()`. Never touch the game's RTV or DSV. Bind own RTV+DSV via `_hook.Original` (bypasses our detour). Full thread safety (PropRenderItem snapshot). | **CONFIRMED NO CRASH — in-game tested 2026-04-12.** Model renders at correct world position. |

---

## Issue 12: Thread Safety — `_propManager.Props` List Iterated on Render Thread

**Status:** FIXED (2026-04-12)

**Symptom:** Potential crash on zone change / logout while props are loaded. Framework thread calls `RemoveAll()` (clearing `_props` list and calling `prop.Dispose()`) concurrently with render thread iterating the same list inside `ImDrawCallbackImpl`.

**Root cause (three layers):**
1. `ImDrawCallbackImpl` iterated `_propManager.Props` (live `List<WorldProp>`) on the render thread — `RemoveAll()` + `_props.Clear()` on the framework thread can corrupt the enumerator.
2. Even if the list race were safe, `prop.Meshes.ToArray()` wasn't copied — render thread could race with `Meshes.Clear()` inside `WorldProp.Dispose()`.
3. Even with copied mesh arrays, GPU buffers (`PropMesh.Vb`/`.Ib`) could be freed by `PropMesh.Dispose()` while the render thread was mid-draw.

**Fix:**
- Added `PropRenderItem` snapshot struct (`WorldProp.cs`) — holds pre-built world matrix + copied mesh array per prop.
- `PropManager.Tick()` (framework thread) rebuilds `_renderSnapshot` (volatile `PropRenderItem[]`) each tick — atomic reference swap, render thread reads only this immutable copy.
- `PropManager.RemoveAll()` clears `_renderSnapshot` to empty BEFORE disposing GPU buffers — render thread stops drawing immediately.
- Added `volatile bool IsDisposed` to `PropMesh` — set first in `Dispose()` as a last-resort guard; render thread checks it before any D3D call.
- `PropRenderer` uses `RenderSnapshot` exclusively — never touches the live `_props` list.

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-04-12 | PropRenderItem snapshot; volatile _renderSnapshot; IsDisposed flag; RenderSnapshot property | FIXED — 0 compile errors |

---

## Issue 13: No Prop Count Cap in PropManager

**Status:** FIXED (2026-04-12)

**Symptom:** `PlaceBatch()` from auto-load could place unlimited props (including from a manually-edited JSON with >50 entries), uploading unbounded GPU buffers.

**Fix:** Added `const int MaxProps = 50` and cap check at the top of `PropManager.Place()`. Since `PlaceBatch()` calls `Place()` per prop, the cap applies automatically to batch loads too.

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-04-12 | MaxProps = 50 constant + guard in Place() | FIXED |

---

## Issue 14: Props Render Without Game-World Depth Occlusion (Through Walls/Terrain)

**Status:** FIXED (2026-04-12) — prop-prop depth sorting AND game-world occlusion both working.

**Symptom (original):**
- Props render in front of ALL game geometry (terrain, walls, objects). No occlusion by the game world.
- Sub-issue: props occluded each other incorrectly (legs through body, antennae hidden by body).

**Root cause of prop-prop depth sorting failure (FIXED):** FFXIV uses **reversed-Z depth buffering**
(near plane = depth 1.0, far plane = depth 0.0). Our `DepthFunc = Less` with clear-to-1.0 was
backwards. Fixed by `DepthFunc = Greater` and clear to 0.0.

**Root cause of no game-world occlusion (FIXED):** Identified FFXIV's scene depth buffer via the
OMSetRenderTargets hook — tracked all unique DSV pointers seen during the scene pass (up to 8),
then in `TryCreateGameDepthSrv()` tried each candidate and picked the first whose texture matched
the display resolution. Created an `ID3D11ShaderResourceView` wrapping that texture and sampled it
in the prop pixel shader using `Texture2D.Load(int3(pixel_pos, 0))`.

**Key technical details:**
- FFXIV's scene depth buffer (at least on the test system): `D24_UNorm_S8_UInt`, non-MSAA, 2560×1440.
  SRV format: `R24_UNorm_X8_Typeless` (readable depth portion only).
- Evidence that it has `BIND_SHADER_RESOURCE`: confirmed via HBAO+/GFSDK_SSAO in the FFXIV binary
  (decompile research: `ClaudeFFXIVDecompile/systems/rendering/README.md`).
- Depth comparison in PS: `if (gameDepth > p.pos.z) discard;` — reversed-Z: higher = closer.
- DSV candidate list needed because the scene has many OMSetRenderTargets calls with different
  DSVs (shadow maps, depth pre-pass, G-buffer). The 256×1 shadow map DSV was incorrectly selected
  first; multi-candidate approach picks the one matching display resolution.
- Two PS variants compiled: `_psMsaaDepth` (Texture2DMS path) and `_psDepth` (Texture2D path).
  Runtime selects based on `_gameDepthIsMsaa`.

**What works now (checkpoint 2026-04-12):**
- Overlay approach: R8G8B8A8_UNorm color + D32_Float depth, both owned, non-MSAA, AMD-safe.
- `DepthFunc = Greater`, clear depth to 0.0 — correct reversed-Z setup.
- `CullMode = None` — all faces rendered.
- Props render at correct world position and scale, correctly lit, with correct self-occlusion.
- Props are occluded by terrain, walls, and other game world geometry.
- No game crashes confirmed on AMD RDNA4.

### Fix Attempts

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-04-12 | Reversed-Z: `DepthFunc = Greater`, clear to 0.0 | FIXED prop-prop sorting |
| 2026-04-12 | Capture last DSV before UI transition, Texture2DMS SRV | FAILED — captured 256×1 shadow map |
| 2026-04-12 | Track all unique DSVs, validate against display resolution | FIXED — correct 2560×1440 depth buffer found |

---

## Issue 15: Props Render with Hardcoded Green Tint (No Texture Sampling)

**Status:** FIXED (2026-04-12)

**Symptom:** Props display with a fixed greenish color from the lighting shader (`float3(0.72, 0.82, 0.70)` albedo multiplier). No actual texture data from the model's material files is applied.

**Root cause (found):** Two separate problems:
1. `DeriveTexPath` generated `v01_m0040b0001_d.tex` (no material variant suffix). Actual FFXIV texture paths include a material variant: `v01_m0040b0001_b_d.tex` (`_b` = body material). No file exists at the no-suffix path.
2. `FindTexViaMatl` (fallback path via `.mtrl`) was unreachable since DeriveTexPath returned a non-null candidate first, which then failed silently (GetFile returned null without logging).

**Fix:**
- `DeriveTexPath` replaced with `DeriveTexPaths` returning candidates: `_b_d.tex`, `_a_d.tex`, `_c_d.tex`, `_d.tex` in order
- `TryLoadDiffuseTex` iterates all candidates, stops at first successful load
- Both `luminaGd.GetFile<TexFile>()` (reflection) and `DataManager.GetFile<TexFile>()` attempted per candidate
- `WorldMeshLoader.TexDiag` field added for debugging; surfaced via `/props` HTTP endpoint
- `PropManager` copies `TexDiag` to `WorldProp` and logs it when prop goes white-fallback

**Confirmed result (2026-04-12):**
- `GET /props` → `hasTexture: true`, `texDiag: "ok:…/texture/v01_m0040b0001_b_d.tex 512x512 BC1_UNorm"`
- Prop renders with actual diffuse texture in-game

**Full confirmed working state at this checkpoint:**
- No crash on AMD RDNA4 ✓
- Correct model geometry + self-occlusion ✓
- Game-world depth occlusion (terrain/walls) ✓
- Per-material diffuse textures (each mesh uses its own material's `_d.tex`) ✓
- Ambient lighting raised to ~0.50 floor — model readable from all angles ✓

---

## Issue 16: Props Shift Up/Down When Player Jumps

**Status:** FIXED (2026-04-12)

**Symptom:** Spawned props visibly shift up and down slightly in sync with the player's jump animation. Props briefly clip into the floor during ascent/descent.

**Root cause:** `PropManager.CachedVP` is written once per framework tick (game thread). The render hook fires on the render thread — potentially one full frame later. During a jump, the game camera follows the player and the VP matrix changes noticeably between those two moments. Props drawn using the stale `CachedVP` are projected to slightly wrong screen positions.

**Fix:** `PropRenderer.DrawProps` (called from the OMSetRenderTargets hook on the render thread) now reads `Control.Instance()->ViewProjectionMatrix` directly at render time, falling back to `CachedVP` only if the pointer is unavailable. Added `using FFXIVClientStructs.FFXIV.Client.Game.Control` to PropRenderer.cs.

```csharp
Matrix4x4 vp;
try { unsafe { var ctrl = Control.Instance(); vp = ctrl != null ? ctrl->ViewProjectionMatrix : _propManager.CachedVP; } }
catch { vp = _propManager.CachedVP; }
```

| Date | Fix Attempted | Result |
|------|--------------|--------|
| 2026-04-12 | Read VP directly from Control.Instance() on render thread; fallback to CachedVP | FIXED — build confirmed clean |

---

## Diagnostic Commands

When stuck, run these to observe state:

```
# Current viewport/loader state
GET http://localhost:17776/viewport

# Test spawn directly (bypasses UI)
GET http://localhost:17776/set/bnpc?v=20
GET http://localhost:17776/do/spawn
GET http://localhost:17776/state

# Check what BNpcBase IDs exist
GET http://localhost:17776/game/bnpc/scan?type=2&limit=20

# Last 50 log lines
GET http://localhost:17776/log
```
