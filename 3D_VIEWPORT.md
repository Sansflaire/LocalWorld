# LocalWorld — 3D Model Viewport Design

A self-contained D3D11 model viewer rendered into an ImGui texture,
displayed inside the NPC Browser window. Enter a BNpcBase ID, see the
model rendered in a small viewport, spin it with the mouse, hit Spawn.

---

## Architecture Overview

```
BNpcBase ID
    │
    ▼
Lumina: resolve model paths
    │  BNpcBase → ModelChara → MDL path
    │  BNpcBase → BNpcCustomize → race/gender/face → body MDL + face MDL
    │  BNpcBase → NpcEquip → equipment MDL paths
    │
    ▼
ModelLoader (background thread)
    │  Lumina.Models → parse .mdl → vertices, indices, submesh list
    │  Lumina.Data   → load .tex → RGBA pixel data
    │
    ▼
ViewportRenderer (D3D11, framework thread)
    │  Upload vertex/index buffers
    │  Upload textures as Shader Resource Views
    │  Draw into offscreen RenderTargetView (RTV)
    │
    ▼
ImGui.Image(rtvTexture)   ← displayed inside BrowserWindow
```

---

## Device Acquisition

Already solved by FFXIV-TV. Copy verbatim:

```csharp
var kernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
nint devicePtr   = (nint)kernelDevice->D3D11Forwarder;
_device  = new ID3D11Device(devicePtr);
_device.AddRef();
_context = _device.ImmediateContext;
```

The device is the game's own D3D11 device. We render into a separate
offscreen texture — we never touch the game's swap chain or render targets.
No vtable hooks needed (unlike FFXIV-TV's scene inject — we render entirely
into our own RTV).

NuGet required: `Vortice.Windows` (same as FFXIV-TV, already in the repo).

---

## Offscreen Render Target

Create a `Texture2D` with `BindFlags.RenderTarget | BindFlags.ShaderResource`.
The ShaderResource view is what Dalamud's `ITextureProvider` wraps for ImGui.

```csharp
var texDesc = new Texture2DDescription
{
    Width     = ViewportW,
    Height    = ViewportH,
    MipLevels = 1,
    ArraySize = 1,
    Format    = Format.R8G8B8A8_UNorm,
    SampleDescription = new SampleDescription(1, 0),
    Usage     = ResourceUsage.Default,
    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
};
_rtTexture = _device.CreateTexture2D(texDesc);
_rtv = _device.CreateRenderTargetView(_rtTexture);
_srv = _device.CreateShaderResourceView(_rtTexture);
```

Depth buffer (needed for correct occlusion between submeshes):

```csharp
var dsDesc = new Texture2DDescription { Format = Format.D32_Float, BindFlags = BindFlags.DepthStencil, ... };
_dsv = _device.CreateDepthStencilView(_device.CreateTexture2D(dsDesc));
```

To display in ImGui, register the SRV pointer as a texture handle:

```csharp
// Dalamud wraps raw SRV pointers — same trick used by ITextureProvider internally
_imguiHandle = (ImTextureID)_srv.NativePointer;
```

Then `ImGui.Image(_imguiHandle, new Vector2(ViewportW, ViewportH))`.

---

## Lumina Model Loading

### Dependency

```xml
<PackageReference Include="Lumina.Models" Version="*" />
```

This package adds the `.mdl` reader on top of Lumina core.

### Model Path Resolution

FFXIV model paths follow strict conventions. Given `ModelChara`:
- `Type` (byte): 1=Humanoid, 2=Monster, 3=Demihuman
- `Model` (ushort): model number → `m{model:04d}`
- `Base` (byte): base number → `b{base:04d}`
- `Variant` (byte): variant → `v{variant:04d}`

**Monster** (Type=2):
```
chara/monster/m{model:04d}/obj/body/b{base:04d}/model/m{model:04d}b{base:04d}.mdl
```

**Demihuman** (Type=3):
```
chara/demihuman/d{model:04d}/obj/body/e{base:04d}/model/d{model:04d}e{base:04d}.mdl
```

**Humanoid** (Type=1) — more complex; body is race+gender+body-type dependent:
```
chara/human/c{raceCode:04d}/obj/body/b{bodyId:04d}/model/c{raceCode:04d}b{bodyId:04d}.mdl
chara/human/c{raceCode:04d}/obj/face/f{faceId:04d}/model/c{raceCode:04d}f{faceId:04d}.mdl
chara/human/c{raceCode:04d}/obj/hair/h{hairId:04d}/model/c{raceCode:04d}h{hairId:04d}.mdl
```

Race codes (from Lumina `Race` sheet, `ChrRace` column):
- Hyur Midlander M: 0101, F: 0201
- Hyur Highlander M: 0301, F: 0401
- Elezen M: 0501, F: 0601
- Lalafell M: 0701, F: 0801
- Miqo'te M: 0901, F: 1001
- Roegadyn M: 1101, F: 1201
- Au Ra M: 1301, F: 1401
- Hrothgar M: 1501, F: 1601
- Viera M: 1701, F: 1801

### Loading via Lumina

```csharp
var gameData = new GameData(@"C:\...\sqpack");   // or use Plugin.DataManager's internal GameData
var mdlFile  = gameData.GetFile<MdlFile>(mdlPath);
var model    = new Model(mdlFile, Model.ModelLod.High);

foreach (var mesh in model.Meshes)
{
    // mesh.Vertices → position, normal, UV, bone weights/indices
    // mesh.Indices  → triangle list
}
```

`Plugin.DataManager` exposes `IDataManager.GetFile<T>(string path)` — no need to
instantiate a separate `GameData`. Use that directly.

---

## Shader Pipeline

### Vertex Layout

FFXIV MDL vertices contain (varies by mesh; check `mesh.Vertices[0]` fields):
- `Position` — `Vector3` (always present)
- `Normal` — `Vector3`
- `UV` — `Vector2` (first UV set)
- `BlendWeights` — `Vector4` (bone skinning weights)
- `BlendIndices` — `byte[4]` (bone indices into skeleton)

For Phase 1 (no skinning), ignore blend data. Upload position+normal+UV only.

```hlsl
// Vertex shader — Phase 1 (rigid, no bones)
struct VSIn  { float3 pos : POSITION; float3 norm : NORMAL; float2 uv : TEXCOORD0; };
struct VSOut { float4 pos : SV_Position; float3 norm : NORMAL; float2 uv : TEXCOORD0; };

cbuffer PerFrame : register(b0)
{
    float4x4 WorldViewProj;
    float4x4 World;
};

VSOut main(VSIn v)
{
    VSOut o;
    o.pos  = mul(float4(v.pos, 1.0), WorldViewProj);
    o.norm = mul(v.norm, (float3x3)World);
    o.uv   = v.uv;
    return o;
}
```

```hlsl
// Pixel shader — Phase 1 (diffuse-only, no colorset)
Texture2D    DiffuseTex : register(t0);
SamplerState Samp       : register(s0);

float4 main(VSOut p) : SV_Target
{
    float3 light = normalize(float3(0.5, 1.0, 0.5));
    float  ndl   = saturate(dot(normalize(p.norm), light)) * 0.7 + 0.3;
    float4 col   = DiffuseTex.Sample(Samp, p.uv);
    return float4(col.rgb * ndl, col.a);
}
```

---

## Texture Loading

FFXIV textures are `.tex` files in SqPack. Lumina can decode them to RGBA:

```csharp
var texFile = Plugin.DataManager.GetFile<TexFile>(texPath);
var rgba    = texFile.GetRgbaImageData(); // byte[] — width * height * 4

// Upload to D3D11:
var desc = new Texture2DDescription { Width = texFile.Header.Width, Height = texFile.Header.Height,
    Format = Format.R8G8B8A8_UNorm, MipLevels = 1, BindFlags = BindFlags.ShaderResource, ... };
var tex = _device.CreateTexture2D(desc, [new SubresourceData(dataPtr, texFile.Header.Width * 4)]);
```

Texture paths for a mesh come from the MDL material list:
```csharp
foreach (var mat in model.Materials)
{
    // mat.TexturePaths contains relative paths like "chara/common/texture/..."
}
```

---

## Camera / Orbit Controls

Simple spherical orbit camera controlled by mouse drag in the viewport rect.

State: `_azimuth` (yaw), `_elevation` (pitch), `_distance`, `_target` (Vector3, model center).

```csharp
// On mouse drag over ImGui.Image:
_azimuth   += dx * 0.5f;
_elevation  = Math.Clamp(_elevation + dy * 0.5f, -89f, 89f);

// On scroll wheel:
_distance = Math.Clamp(_distance - scroll * 0.5f, 0.5f, 20f);

// Build view matrix each frame:
float azRad = MathF.PI / 180f * _azimuth;
float elRad = MathF.PI / 180f * _elevation;
var camPos  = _target + _distance * new Vector3(
    MathF.Cos(elRad) * MathF.Sin(azRad),
    MathF.Sin(elRad),
    MathF.Cos(elRad) * MathF.Cos(azRad));
var view    = Matrix4x4.CreateLookAt(camPos, _target, Vector3.UnitY);
var proj    = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, (float)W / H, 0.01f, 100f);
```

Note: FFXIV uses reversed-Z (near=1, far=0). **The viewport renderer does NOT.**
We control our own projection matrix entirely — use standard Z (near=0, far=1). No game
matrices involved.

---

## Phase Plan

### Phase 1 — Monster/Demihuman rigid mesh
**Goal:** Any BNpcBase ID with a monster or demihuman model renders in the viewport.

1. `ViewportRenderer` class — device acquire, RTV/DSV creation, shader compile
2. `ModelLoader` — MDL load, vertex buffer upload, texture load for diffuse only
3. Path resolver for Type=2 (monster) and Type=3 (demihuman) — straightforward convention
4. Orbit camera
5. Integrate into BrowserWindow — viewport ImGui.Image below the info section

No skinning, no colorset, diffuse lighting only. Expected to work for ~80% of
non-humanoid BNpcBase IDs immediately.

### Phase 2 — Humanoid body + face
**Goal:** Humanoid BNpcBase IDs render race/gender-correct body and face meshes.

1. Resolve race code from `BNpcCustomize.Race` + `Gender`
2. Load body MDL: `c{race}b{body}.mdl` — body ID is usually `0001`
3. Load face MDL: `c{race}f{face:04d}.mdl` from `BNpcCustomize.Face`
4. Render both meshes in the same draw call
5. Hair: `c{race}h{hair:04d}.mdl` from `BNpcCustomize.HairStyle`

### Phase 3 — Equipment overlay
**Goal:** NpcEquip slots (body armor, hands, legs, feet, head) render over the base body.

1. Resolve NpcEquip from `BNpcBase.NpcEquip`
2. Each slot has a model ID that resolves to an equipment MDL path
3. Equipment paths: `chara/equipment/e{equipId:04d}/model/c{race}e{equipId:04d}_{slot}.mdl`
4. Render equipment meshes on top of body

### Phase 4 — Colorset / FFXIV materials
**Goal:** Correct NPC coloring (skin tone, hair color, eye color, equipment dye).

FFXIV materials use a `_colorset.tex` — a 16x8 RGBA lookup table that maps
colorset row → diffuse/specular/emissive values. This is layered over the base
diffuse via a specular mask in the normal map's alpha channel.

1. Load `_colorset.tex` alongside each material
2. Extend pixel shader: sample colorset row based on `BNpcCustomize` color indices
3. Apply skin tone / hair color from customize data

This phase is optional — Phase 1-3 with untinted textures is already very recognizable.

### Phase 5 — Skeletal pose (T-pose only)
**Goal:** Humanoid meshes render in correct T-pose instead of collapsed at origin.

1. Load `.sklb` (skeleton binary) from `chara/human/c{race}/skeleton/base/b0001/skl_c{race}b0001.sklb`
2. Parse bone transforms (rest pose)
3. Upload bone matrix palette to cbuffer
4. Enable bone skinning in vertex shader (`BlendWeights` + `BlendIndices`)

Animation playback (beyond T-pose) is out of scope — that requires `.pap` animation
files and a full animation system.

---

## Key Risks

| Risk | Mitigation |
|------|-----------|
| MDL vertex layout varies by mesh type | Check `VertexElement` descriptor per mesh; build input layout dynamically |
| Lumina.Models API changes between FFXIV patches | Pin Lumina.Models version; test after each patch |
| Some BNpcBase rows reference invalid MDL paths | Wrap all file loads in try/catch; show placeholder cube on error |
| Humanoid race code resolution is fiddly | Start with Type=2 (monster) only; add humanoids in Phase 2 |
| Colorset is complex | Skip Phase 4 until Phases 1-3 are solid |
| Thread safety: D3D calls must be on one thread | Dedicate a render thread or use framework thread; never call from HTTP thread |

---

## Integration Points with Existing Code

- **`BrowserWindow`**: add `ViewportRenderer _viewport` field; call `_viewport.Render()` each `Draw()`;
  display with `ImGui.Image(_viewport.SrvHandle, new Vector2(ViewportW, ViewportH))`
- **`BNpcInfo`**: add `string[] MdlPaths` so the resolver communicates paths to the loader
- **`ModelLoader`**: background Task that resolves paths + uploads GPU buffers;
  sets a `bool IsReady` flag when done; `ViewportRenderer` polls it
- **`StatusApi`**: no changes needed — the viewport is purely visual

---

## File Layout (proposed)

```
LocalWorld/src/
    Viewport/
        ViewportRenderer.cs   — D3D11 device, RTV, draw loop
        ModelLoader.cs        — Lumina MDL → GPU buffers (background thread)
        MdlPathResolver.cs    — BNpcBase → .mdl file paths
        OrbitCamera.cs        — spherical camera math
        Shaders/
            ModelVS.hlsl
            ModelPS.hlsl
```

Shaders compile at build time via `Vortice.D3DCompiler` (same as FFXIV-TV) and are embedded
as byte arrays or loaded from disk beside the DLL.

---

## Estimated Complexity

| Phase | Complexity | What unlocks it |
|-------|-----------|-----------------|
| 1 (monster mesh, rigid) | Medium | ~400-600 lines new code; Vortice already wired |
| 2 (humanoid body+face) | Medium | Race code table + multi-mesh draw |
| 3 (equipment overlay) | Medium-High | Equipment path convention; 13 potential meshes |
| 4 (colorset) | High | Shader rewrite; FFXIV material reverse-engineering |
| 5 (T-pose skeleton) | High | .sklb parser; GPU skinning cbuffer |

Phase 1 is the right starting point. Monsters and demihumans cover a huge portion
of useful BNpcBase IDs and require no skeleton or colorset.
