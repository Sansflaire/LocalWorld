using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;

using Lumina.Excel.Sheets;

namespace LocalWorld.World;

/// <summary>
/// Downloads and caches the ResLogger2 crowdsourced FFXIV path list.
/// Provides bg/ MDL path lists filtered by zone prefix or full bgcommon/ listing.
///
/// Source: https://rl2.perchbird.dev/download/export/CurrentPathList.gz
/// The export is a gzip-compressed newline-delimited text file of every file path
/// the game has opened while ResLogger2 was installed. Refreshed ~every 12 hours.
/// </summary>
public sealed class BgPathDatabase : IDisposable
{
    private const string ExportUrl   = "https://rl2.perchbird.dev/download/export/CurrentPathList.gz";
    private const int    MaxCacheAgeH = 24;

    private readonly string _cachePath;

    public bool    IsReady   { get; private set; }
    public string? LoadError { get; private set; }
    public int     PathCount { get; private set; }

    // All bg/ and bgcommon/ .mdl paths from the export (populated on load thread)
    private List<string> _allBgMdlPaths = new();

    // Zone-prefix cache: prefix string → filtered list (built lazily, framework thread only)
    private readonly Dictionary<string, List<string>> _byPrefix = new();
    private readonly object _lock = new();

    public BgPathDatabase(string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);
        _cachePath = Path.Combine(cacheDir, "bg_path_cache.txt.gz");
    }

    public void StartLoad()
    {
        var t = new Thread(LoadThread) { IsBackground = true, Name = "LocalWorld-BgPathDb" };
        t.Start();
    }

    // ── Background load ──────────────────────────────────────────────────────

    private void LoadThread()
    {
        try
        {
            bool cacheValid = File.Exists(_cachePath)
                && (DateTime.UtcNow - File.GetLastWriteTimeUtc(_cachePath)).TotalHours < MaxCacheAgeH;

            List<string> paths;

            if (cacheValid)
            {
                Plugin.Log.Info("[BgPathDb] Loading from disk cache...");
                paths = ReadGzFile(_cachePath);
                Plugin.Log.Info($"[BgPathDb] Loaded {paths.Count} cached paths.");
            }
            else
            {
                Plugin.Log.Info("[BgPathDb] Downloading ResLogger2 path list...");
                var raw = Download();
                // Filter before caching so the cache file stays small
                paths = raw
                    .Where(p => (p.StartsWith("bg/", StringComparison.Ordinal)
                              || p.StartsWith("bgcommon/", StringComparison.Ordinal))
                             && p.EndsWith(".mdl", StringComparison.Ordinal))
                    .ToList();
                WriteGzFile(_cachePath, paths);
                Plugin.Log.Info($"[BgPathDb] Downloaded {raw.Count} paths, {paths.Count} bg/ MDL kept. Cached.");
            }

            lock (_lock)
            {
                _allBgMdlPaths = paths;
                PathCount      = paths.Count;
                IsReady        = true;
            }

            Plugin.Log.Info($"[BgPathDb] Ready — {paths.Count} bg/ MDL paths.");
        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
            Plugin.Log.Error(ex, "[BgPathDb] Failed to load path list.");
        }
    }

    private static List<string> Download()
    {
        using var client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(90);
        var bytes = client.GetByteArrayAsync(ExportUrl).GetAwaiter().GetResult();
        return Decompress(bytes);
    }

    private static List<string> ReadGzFile(string path)
        => Decompress(File.ReadAllBytes(path));

    private static List<string> Decompress(byte[] bytes)
    {
        using var ms     = new MemoryStream(bytes);
        using var gz     = new GZipStream(ms, CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        return new List<string>(
            reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static void WriteGzFile(string path, List<string> lines)
    {
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Optimal);
        using var sw = new StreamWriter(gz);
        foreach (var line in lines)
            sw.WriteLine(line);
    }

    // ── Public query API (call from framework thread) ────────────────────────

    /// <summary>
    /// Returns all bg/ MDL paths whose path starts with the given prefix.
    /// Results are cached by prefix for fast repeated calls.
    /// </summary>
    public List<string> GetPathsWithPrefix(string prefix)
    {
        lock (_lock)
        {
            if (!IsReady) return [];
            if (_byPrefix.TryGetValue(prefix, out var cached)) return cached;

            var result = _allBgMdlPaths
                .Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();
            result.Sort(StringComparer.Ordinal);
            _byPrefix[prefix] = result;
            return result;
        }
    }

    /// <summary>
    /// Returns all bgcommon/ MDL paths (housing, world objects).
    /// </summary>
    public List<string> GetBgCommonPaths()
    {
        lock (_lock)
        {
            if (!IsReady) return [];
            const string Prefix = "bgcommon/";
            if (_byPrefix.TryGetValue(Prefix, out var cached)) return cached;

            var result = _allBgMdlPaths
                .Where(p => p.StartsWith(Prefix, StringComparison.Ordinal))
                .ToList();
            result.Sort(StringComparer.Ordinal);
            _byPrefix[Prefix] = result;
            return result;
        }
    }

    /// <summary>
    /// Derives the bg/ prefix for a territory from the TerritoryType.Bg Excel field.
    /// e.g. TerritoryType 128 (Limsa) → "bg/ffxiv/sea_s1/twn/s1t1"
    /// Returns null if the territory has no usable bg prefix.
    /// </summary>
    public static string? GetBgPrefixForTerritory(ushort territoryId)
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<TerritoryType>();
            if (sheet == null) return null;
            var row = sheet.GetRow(territoryId);
            var bg  = row.Bg.ToString();
            if (string.IsNullOrEmpty(bg)) return null;

            // Bg field looks like "ffxiv/sea_s1/twn/s1t1/level/s1t1"
            // Strip "/level/..." to get the zone tree root
            var levelIdx = bg.LastIndexOf("/level/", StringComparison.Ordinal);
            return "bg/" + (levelIdx >= 0 ? bg[..levelIdx] : bg);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() { }
}
