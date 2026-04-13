using System;
using System.Collections.Generic;
using System.Numerics;

using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace LocalWorld;

/// <summary>
/// Manages the lifecycle of locally-spawned BattleChara actors.
/// All public methods must be called from the game/framework thread.
/// </summary>
public sealed unsafe class ActorManager : IDisposable
{
    private const int MaxActors = 50;

    private readonly List<ushort>             _trackedIndexes = new();
    private readonly Dictionary<ushort, int>  _pendingSetup   = new(); // idx -> ticks remaining

    public int  Count      => _trackedIndexes.Count;
    public uint BNpcBaseId { get; set; } = 0; // 0 = skip SetupBNpc; set to a BNpcBase row ID for a visible model

    /// <summary>
    /// Spawns a new BattleChara at the given world position.
    /// The actor becomes visible once IsReadyToDraw() (processed in Tick).
    /// </summary>
    public bool SpawnActor(Vector3 position, float rotation, out uint actorId)
    {
        actorId = 0;

        if (_trackedIndexes.Count >= MaxActors)
        {
            Plugin.Log.Warning("[LocalWorld] Actor cap (50) reached — spawn refused.");
            return false;
        }

        try
        {
            var com = ClientObjectManager.Instance();
            if (com == null)
            {
                Plugin.Log.Warning("[LocalWorld] ClientObjectManager.Instance() returned null.");
                return false;
            }

            uint idx = com->CreateBattleCharacter(0xFFFFFFFF, 0);
            if (idx == 0xFFFFFFFF)
            {
                Plugin.Log.Warning("[LocalWorld] CreateBattleCharacter: no free slot available.");
                return false;
            }

            var obj = com->GetObjectByIndex((ushort)idx);
            if (obj == null)
            {
                Plugin.Log.Warning($"[LocalWorld] GetObjectByIndex({idx}) returned null after spawn.");
                return false;
            }

            obj->Position = position;
            obj->Rotation = rotation;
            // Defer EnableDraw — call SetupBNpc first, then EnableDraw together after N ticks.
            _pendingSetup[(ushort)idx] = 5;
            _trackedIndexes.Add((ushort)idx);

            actorId = obj->EntityId;
            Plugin.Log.Information($"[LocalWorld] Spawned (pending draw): idx={idx} entityId={actorId} pos={position}");
            PublishSpawned(actorId, position);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LocalWorld] SpawnActor threw unexpectedly.");
            return false;
        }
    }

    /// <summary>
    /// Call from Framework.Update every tick.
    /// Counts down pending actors and calls SetupBNpc once they've had time to initialize.
    /// </summary>
    public void Tick()
    {
        if (_pendingSetup.Count == 0) return;

        try
        {
            var com = ClientObjectManager.Instance();
            if (com == null) return;

            // Snapshot keys to avoid modifying the dictionary while iterating it
            var keys = new List<ushort>(_pendingSetup.Keys);
            var done = new List<ushort>();

            foreach (ushort idx in keys)
            {
                if (!_pendingSetup.TryGetValue(idx, out int ticks)) continue;
                ticks--;

                if (ticks > 0) { _pendingSetup[idx] = ticks; continue; }

                done.Add(idx);

                var obj = com->GetObjectByIndex(idx);
                if (obj == null) continue;

                try
                {
                    if (BNpcBaseId > 0)
                    {
                        var chara = (Character*)obj;
                        chara->CharacterSetup.SetupBNpc(BNpcBaseId, 0);
                        Plugin.Log.Information($"[LocalWorld] SetupBNpc({BNpcBaseId}) applied to idx={idx}.");
                    }
                    obj->EnableDraw();
                    Plugin.Log.Information($"[LocalWorld] EnableDraw called for idx={idx}.");
                }
                catch (Exception ex)
                {
                    Plugin.Log.Warning($"[LocalWorld] Setup idx={idx} threw: {ex.Message}");
                }
            }

            foreach (var idx in done)
                _pendingSetup.Remove(idx);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LocalWorld] ActorManager.Tick threw.");
        }
    }

    /// <summary>
    /// Despawns all tracked actors. Safe to call multiple times (idempotent).
    /// </summary>
    public void DespawnAll()
    {
        _pendingSetup.Clear();  // Dictionary.Clear()
        if (_trackedIndexes.Count == 0) return;

        int count = _trackedIndexes.Count;
        try
        {
            var com = ClientObjectManager.Instance();
            if (com != null)
            {
                foreach (var idx in _trackedIndexes)
                {
                    try
                    {
                        var obj = com->GetObjectByIndex(idx);
                        uint entityId = obj != null ? obj->EntityId : 0;
                        com->DeleteObjectByIndex(idx, 0);
                        if (entityId != 0) PublishDespawned(entityId);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.Error(ex, $"[LocalWorld] DeleteObjectByIndex({idx}) threw.");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LocalWorld] DespawnAll outer threw.");
        }
        finally
        {
            _trackedIndexes.Clear();
            Plugin.Log.Information($"[LocalWorld] DespawnAll: cleared {count} actor(s).");
        }
    }

    // IPC publishing — Phase 2 (LocalCollidables integration)
    private static void PublishSpawned(uint actorId, Vector3 position) { }
    private static void PublishDespawned(uint actorId) { }

    public void Dispose() => DespawnAll();
}
