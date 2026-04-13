# LocalWorld — Get Started

## What This Plugin Does

Spawns static game models (rocks, trees, barrels, furniture, environmental props) into the FFXIV world that only the local player sees. The game server has zero awareness. Uses direct actor spawn functions from FFXIVClientStructs — no Brio dependency.

This is the **foundation plugin** for the suite. LocalCollidables and NPCDirector both depend on the actor lifecycle patterns established here.

## What's Already Done

- Full folder scaffold: `.sln`, `.csproj`, `.gitignore`, `README.md`, `CLAUDE.md`, `docs/IDEAS.md`
- `src/Plugin.cs` — stub with all lifecycle hooks wired: `TerritoryChanged`, `Logout`, `Dispose()`, command handler, UI draw
- `src/Configuration.cs` — typed config with `Scene` + `PropEntry` schema (zone ID, model path, position, rotation)
- `pluginmaster.json` — ready for GitHub releases once the plugin is functional
- IPC surface designed: `LocalWorld.ActorSpawned` / `LocalWorld.ActorDespawned` for LocalCollidables integration

## What To Build First

**Step 1 — Find the actor spawn function signature.**

This is the critical research task. Look at Brio's source on GitHub:
- Repo: `KodywithaK/Brio` (or search GitHub for "Brio dalamud")
- Find their actor/character spawn service — look for `CharacterManager`, `ActorSpawnService`, or equivalent
- Identify the game function they call to create a new actor in the ObjectTable
- Cross-reference with FFXIVClientStructs to confirm current struct offsets
- Hook it via `IGameInteropProvider.HookFromSignature` or call it directly as a function pointer

Document the confirmed signature in `CLAUDE.md` once found.

**Step 2 — Spawn a test actor.**

Spawn a blank/invisible actor at the player's feet. Confirm:
- ObjectTable slot count goes up by 1
- No crash
- Actor despawns cleanly on zone change (slot count returns to baseline)

**Step 3 — Apply a prop model.**

Set the actor's model to a real game prop. Start with a simple static object — a rock or barrel. Use Lumina to find a valid `bg/` model path:
```csharp
// Example path pattern (confirm via Lumina browser):
// "bg/ffxiv/sea_s1/fld/f1f3/bgparts/f1f3_a1_rock01.mdl"
```

**Step 4 — Wire up ActorManager.**

Replace the `// TODO: actorManager` stubs in `Plugin.cs` with a real `ActorManager` class:
- `List<nint> TrackedActors`
- `SpawnProp(string modelPath, Vector3 position, float rotation) -> nint`
- `DespawnAll()` — called from TerritoryChanged, Logout, Dispose
- Hard cap: refuse spawn if `TrackedActors.Count >= 50`

**Step 5 — IPC registration.**

After each spawn, publish via Dalamud IPC:
```csharp
PluginInterface.GetIpcPublisher<uint, Vector3, Vector3>("LocalWorld.ActorSpawned")
    .SendMessage(actorId, position, extents);
```
LocalCollidables will subscribe to this to register collision volumes.

## Key Technical Rules

- All actor memory writes: `IFramework.RunOnFrameworkThread(() => { ... })`
- Every spawn call wrapped in try/catch — a failed spawn must never crash
- NEVER leave actors without tracking them — add to `TrackedActors` immediately after spawn
- `DespawnAll()` must be safe to call multiple times (idempotent)

## Key Files To Read

- `CLAUDE.md` — actor lifecycle rules, IPC surface, host/client sync plan, accent color
- `docs/IDEAS.md` — full design including prop browser, scene save/load, phase plan
- `src/Plugin.cs` — existing stubs showing where each system hooks in
- `src/Configuration.cs` — Scene/PropEntry schema already defined

## Key References

- **Brio source** (GitHub) — how they spawn actors; start here for the spawn function
- **FFXIVClientStructs** — `Character`, `ObjectTable`, `DrawData` struct layouts
- **Lumina** — use `DataManager.GetExcelSheet<BgObject>()` or browse `.mdl` paths directly
- **vnavmesh** source at `C:\Users\trist\AppData\Roaming\XIVLauncher\installedPlugins\vnavmesh\` — reference for RMI hook pattern (needed for LocalCollidables but good to understand)
- **AutoReactFFXIV** at `devPlugins/AutoReactFFXIV/src/Plugin.cs` — reference for hook setup, IPC, service injection patterns used in this codebase

## Cross-Plugin Contracts

When an actor is spawned, LocalCollidables expects:
```
IPC: "LocalWorld.ActorSpawned"  -> (uint actorId, Vector3 center, Vector3 extents)
IPC: "LocalWorld.ActorDespawned" -> (uint actorId)
```
Publish these even if LocalCollidables isn't loaded (guard the call in try/catch — it's fine if nobody is listening).

## Codebase Conventions

- Target: `net10.0-windows`, API Level 14, `x64`
- All Dalamud DLL refs: `Private="false"`
- UI: PanacheUI mandatory — no raw ImGui as primary UI (see `devPlugins/CLAUDE.md`)
- Author in all manifests: `"Sansflaire"`
- CLAUDE.md is gitignored — never commit it
- Post-build copies `LocalWorld.dll` to `devPlugins/LocalWorld/` for Dalamud hot-reload
