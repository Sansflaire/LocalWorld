# LocalWorld — Research Work Queue

Technical gaps where new knowledge unlocks a concrete improvement to the plugin's core purpose.
Each item links to a dedicated document with the full question set.

Status legend: `OPEN` — not yet researched | `IN PROGRESS` | `DONE`

---

## Category 1: Data Sources

| # | Topic | Status | File |
|---|-------|--------|------|
| 1.1 | BG/ Path Enumeration | DONE | [Research/1.1-BG-Path-Enumeration.md](Research/1.1-BG-Path-Enumeration.md) |
| 1.2 | m1000+ Model Vertex Type Coverage | OPEN | [Research/1.2-M1000-Vertex-Types.md](Research/1.2-M1000-Vertex-Types.md) |
| 1.3 | 32-Bit Index Buffer Detection | OPEN | [Research/1.3-32-Bit-Index-Buffers.md](Research/1.3-32-Bit-Index-Buffers.md) |

## Category 2: Architecture

| # | Topic | Status | File |
|---|-------|--------|------|
| 2.1 | Actor vs. D3D11-Prop Duality | DONE | [Research/2.1-Actor-vs-D3D11-Duality.md](Research/2.1-Actor-vs-D3D11-Duality.md) |
| 2.2 | Weapon Slot + Timeline 5616 | PARTIAL | [Research/2.2-Weapon-Slot-Timeline.md](Research/2.2-Weapon-Slot-Timeline.md) |
| 2.3 | Scene Save/Load Wiring | DONE | [Research/2.3-Scene-Save-Load.md](Research/2.3-Scene-Save-Load.md) |
| 2.4 | Bounds Data Flow to LocalCollidables IPC | OPEN | [Research/2.4-Bounds-Data-Flow-IPC.md](Research/2.4-Bounds-Data-Flow-IPC.md) |

## Category 3: Model Coverage

| # | Topic | Status | File |
|---|-------|--------|------|
| 3.1 | Humanoid Model Path Formula | OPEN | [Research/3.1-Humanoid-Model-Paths.md](Research/3.1-Humanoid-Model-Paths.md) |
| 3.2 | Animation on Spawned Actors | OPEN | [Research/3.2-Animation-Spawned-Actors.md](Research/3.2-Animation-Spawned-Actors.md) |

## Category 4: Rendering Quality

| # | Topic | Status | File |
|---|-------|--------|------|
| 4.1 | PropRenderer Texture Support | DONE | [Research/4.1-PropRenderer-Textures.md](Research/4.1-PropRenderer-Textures.md) |
| 4.2 | ViewportRenderer AMD RDNA4 Crash (float3x3) | DONE | [Research/4.2-ViewportRenderer-AMD-Crash.md](Research/4.2-ViewportRenderer-AMD-Crash.md) |
| 4.3 | LOD Selection for World Props | OPEN | [Research/4.3-LOD-Selection.md](Research/4.3-LOD-Selection.md) |

## Category 5: UX / Interaction

| # | Topic | Status | File |
|---|-------|--------|------|
| 5.1 | World-Space Placement Gizmo | OPEN | [Research/5.1-World-Placement-Gizmo.md](Research/5.1-World-Placement-Gizmo.md) |
| 5.2 | Actor Scale | OPEN | [Research/5.2-Actor-Scale.md](Research/5.2-Actor-Scale.md) |

## Category 6: Integration

| # | Topic | Status | File |
|---|-------|--------|------|
| 6.1 | LocalCollidables IPC Contract | OPEN | [Research/6.1-LocalCollidables-IPC.md](Research/6.1-LocalCollidables-IPC.md) |
| 6.2 | NPCDirector Actor Sharing | OPEN | [Research/6.2-NPCDirector-Actor-Sharing.md](Research/6.2-NPCDirector-Actor-Sharing.md) |

---

## Priority Order

Highest leverage — things the plugin literally cannot do today without them:

1. **1.1** — BG/ path enumeration. The whole point is "spawn rocks, trees, furniture" but there's no browser for those paths.
2. **2.1** — Actor vs D3D11 duality. The architectural question that determines which pipeline is canonical.
3. **2.2** — Weapon slot + timeline 5616. The implementation path for attaching `bg/` models to actors.
4. **4.2** — ViewportRenderer AMD crash. Confirmed pending bug — crashes on AMD RDNA4 whenever browser window draws.
5. **2.3** — Scene save/load. The schema exists; the wiring doesn't. Props disappear every session.
