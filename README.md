# LocalWorld

Spawns locally-visible static props and environmental objects (rocks, trees, furniture) into the FFXIV game world. Only the local player sees them. No Brio dependency — uses direct actor spawn functions from FFXIVClientStructs.

## How It Works

Uses game-internal actor spawn functions (the same path Brio uses internally) to create actors in the ObjectTable. Props are configured with static positions, models from game files, and no behavior loop. All spawned actors are tracked and cleaned up automatically.

## Commands

| Command | Description |
|---------|-------------|
| `/localworld` | Toggle the plugin window |
| `/localworld spawn <modelId> <x> <y> <z>` | Spawn a prop by model ID at a position |
| `/localworld clear` | Despawn all props in current zone |

## Cleanup

All actors are despawned on:
- Zone change (`IClientState.TerritoryChanged`)
- Logout (`IClientState.Logout`)
- Plugin unload (`Dispose()`)

## Actor Budget

Maximum **50 props per zone** to avoid exhausting the ObjectTable (~600 slots total, shared with all visible entities).

## Network Sync (optional)

If other players are running LocalWorld, a host/client TCP sync lets them see the same props spawned at the same positions.

## Dependencies

- **LocalCollidables** (companion plugin): Automatically receives barrier volumes for spawned props.

## Author

Sansflaire
