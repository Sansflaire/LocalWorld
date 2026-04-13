using System;
using System.Collections.Generic;
using System.Threading;

using Lumina.Data.Files;
using Lumina.Excel.Sheets;

namespace LocalWorld.Viewport;

/// <summary>
/// Enumerates HousingFurniture (indoor) and HousingYardObject (outdoor) Excel rows
/// to build browsable MDL path lists for housing items.
///
/// Path formula (from SaintCoinach):
///   Indoor:  bgcommon/hou/indoor/general/{ModelKey:D4}/bgparts/fun_b0_m{ModelKey:D4}.mdl
///   Outdoor: bgcommon/hou/outdoor/general/{ModelKey:D4}/bgparts/gar_b0_m{ModelKey:D4}.mdl
///
/// Existence is verified with Lumina before adding to the list.
/// </summary>
public sealed class HousingFurniturePaths
{
    public record Entry(string Name, string MdlPath);

    public bool        IsReady         { get; private set; }
    public List<Entry> IndoorFurniture  { get; } = new();
    public List<Entry> OutdoorFurniture { get; } = new();

    // Pre-collected sheet data (collected on framework thread before background scan)
    private record IndoorRow(uint ModelKey, string Name);
    private record OutdoorRow(uint ModelKey, string Name);

    private List<IndoorRow>?  _indoorRows;
    private List<OutdoorRow>? _outdoorRows;

    /// <summary>
    /// Collects sheet data synchronously (must be called on the framework thread),
    /// then kicks off a background thread for file-existence verification.
    /// </summary>
    public void StartLoad()
    {
        // Collect Excel sheet data on the current (framework) thread
        _indoorRows  = CollectIndoor();
        _outdoorRows = CollectOutdoor();

        var t = new Thread(LoadThread) { IsBackground = true, Name = "LocalWorld-Housing" };
        t.Start();
    }

    private static List<IndoorRow> CollectIndoor()
    {
        var result = new List<IndoorRow>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<HousingFurniture>();
            if (sheet == null) return result;
            foreach (var row in sheet)
            {
                var key  = row.ModelKey;
                if (key == 0) continue;
                var name = row.Item.ValueNullable?.Name.ToString() ?? $"Furniture {key}";
                result.Add(new IndoorRow(key, name));
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[Housing] Failed to collect indoor sheet: {ex.Message}");
        }
        return result;
    }

    private static List<OutdoorRow> CollectOutdoor()
    {
        var result = new List<OutdoorRow>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<HousingYardObject>();
            if (sheet == null) return result;
            foreach (var row in sheet)
            {
                var key  = row.ModelKey;
                if (key == 0) continue;
                var name = row.Item.ValueNullable?.Name.ToString() ?? $"Yard Object {key}";
                result.Add(new OutdoorRow(key, name));
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[Housing] Failed to collect outdoor sheet: {ex.Message}");
        }
        return result;
    }

    // ── Background thread: verify file existence ──────────────────────────────

    private void LoadThread()
    {
        try
        {
            var luminaGd = Plugin.DataManager.GetType()
                .GetProperty("GameData",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                ?.GetValue(Plugin.DataManager) as Lumina.GameData;

            if (luminaGd == null)
            {
                Plugin.Log.Warning("[Housing] Could not access Lumina.GameData — skipping housing scan.");
                IsReady = true;
                return;
            }

            int indoor = 0, outdoor = 0, missing = 0;

            foreach (var r in _indoorRows ?? [])
            {
                var mdl = $"bgcommon/hou/indoor/general/{r.ModelKey:D4}/bgparts/fun_b0_m{r.ModelKey:D4}.mdl";
                if (!FileExists(luminaGd, mdl)) { missing++; continue; }
                IndoorFurniture.Add(new Entry(r.Name, mdl));
                indoor++;
            }

            foreach (var r in _outdoorRows ?? [])
            {
                var mdl = $"bgcommon/hou/outdoor/general/{r.ModelKey:D4}/bgparts/gar_b0_m{r.ModelKey:D4}.mdl";
                if (!FileExists(luminaGd, mdl)) { missing++; continue; }
                OutdoorFurniture.Add(new Entry(r.Name, mdl));
                outdoor++;
            }

            IsReady = true;
            Plugin.Log.Info($"[Housing] Ready — {indoor} indoor, {outdoor} outdoor, {missing} missing.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[Housing] Load thread failed.");
            IsReady = true; // mark ready so the UI doesn't spin forever
        }
        finally
        {
            _indoorRows  = null;
            _outdoorRows = null;
        }
    }

    private static bool FileExists(Lumina.GameData gd, string path)
    {
        try   { return gd.GetFile<MdlFile>(path) != null; }
        catch { return false; }
    }
}
