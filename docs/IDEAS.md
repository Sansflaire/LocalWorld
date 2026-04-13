# LocalWorld — Ideas & Design Notes

## Core Concept

Place game-native prop models (rocks, trees, furniture, barrels, fences, etc.) anywhere in the world. Only the local player sees them. The server has zero awareness — props have no network presence.

## Why No Brio Dependency

Brio is an excellent tool but it's GPose-focused and its public API may change. We want full control over the spawn lifecycle and IPC surface. The technique is understood (it's the same game functions); we implement it ourselves so we own the code completely.

## The Actor Spawn Chain

The game maintains a `CharacterManager` (or equivalent) that owns the ObjectTable slots. To spawn a local actor:
1. Find a free ObjectTable slot
2. Call the game's internal character creation function with the desired model/customize data
3. Set position/rotation
4. Flag as "local" so it doesn't trigger any server sync

Research path:
- Read Brio source (GitHub: KodywithaK/Brio) specifically `ActorSpawnService.cs` or equivalent
- Cross-reference with FFXIVClientStructs for current struct offsets
- Confirm spawn function signature works with a test spawn (null model / invisible actor first)

## Prop Model Discovery

Props in FFXIV use `bg/` model paths. Examples:
- `bg/ffxiv/sea_s1/fld/f1f3/bgparts/f1f3_a1_rock01.mdl` — rock
- `bg/ffxiv/wil_w1/fld/w1f1/bgparts/...` — La Noscea vegetation

Lumina can enumerate these. Plan:
1. Build a simple prop browser in the plugin window that uses Lumina to list `.mdl` files by zone prefix
2. Preview by spawning and despawning quickly
3. Save favorites to config

## Configuration Schema

```json
{
  "Scenes": [
    {
      "name": "My Forest",
      "zone": 148,
      "props": [
        { "modelPath": "bg/ffxiv/.../rock01.mdl", "position": [0,0,0], "rotation": 0.0 }
      ]
    }
  ]
}
```
Auto-load scene when entering matching zone.

## Phase 1 (MVP)

- Spawn a single static actor at player position via command
- Confirm it visually appears and doesn't crash
- Confirm despawn on zone change
- Confirm ObjectTable slot count returns to baseline

## Phase 2

- Scene save/load (JSON config)
- Prop browser (Lumina model list)
- Gizmo-style drag-to-place in world (using WorldToScreen + mouse ray)
- TCP sync for multiplayer prop sharing

## Phase 3

- Animated props (water, fire, windmill, etc.) — requires looping animation trigger
- Light sources? (research if local lighting is possible)
- Collision auto-registration via LocalCollidables IPC
