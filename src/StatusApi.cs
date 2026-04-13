using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text;
using System.Threading;

using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Lumina.Excel.Sheets;

using LocalWorld.Viewport;
using LocalWorld.Windows;
using LocalWorld.World;

namespace LocalWorld;

/// <summary>
/// HTTP debug API on http://localhost:17776/
///
/// PLUGIN STATE
///   GET /version          — confirm loaded build and port
///   GET /state            — actor count, zone, player pos, bnpc setting
///   GET /actors           — all objects in the object table
///
/// VIEWPORT / MODEL LOADER
///   GET /viewport         — D3D11 device state, mesh count, loader state, camera, last path
///   GET /do/preview?id=N  — trigger a BNpcBase preview (resolves path + loads model)
///   GET /do/previewpath?path=chara/... — load a specific MDL path directly
///   GET /mdlpath?id=N     — resolve MDL path for a BNpcBase ID without loading
///
/// ACTOR ACTIONS
///   GET /do/spawn         — spawn actor at player position
///   GET /do/despawn       — despawn all actors
///   GET /set/bnpc?v=N     — set BNpcBase ID for next spawn
///
/// LUMINA DATA BROWSER
///   GET /game/bnpc/info?id=N       — full BNpcBase row info (type, path, customize)
///   GET /game/bnpc/scan?type=N&limit=M — scan BNpcBase by ModelChara.Type (1=human,2=monster,3=demihuman)
///   GET /game/bnpc/monster         — shortcut: type=2, limit=200
///   GET /game/bnpc/demihuman       — shortcut: type=3, limit=200
///   GET /game/bnpc/humanoid        — shortcut: type=1, limit=200
///   GET /game/mdl/exists?path=...  — check if an MDL path exists in game data
///
/// DIAGNOSTICS
///   GET /log              — last 50 plugin log lines captured by LogSink
/// </summary>
internal sealed class StatusApi : IDisposable
{
    private const string Prefix = "http://localhost:17776/";

    private readonly HttpListener _listener = new();
    private readonly Thread       _thread;
    private volatile bool         _running;

    private ActorManager?  _actorManager;
    private BrowserWindow? _browserWindow;
    private PropManager?   _propManager;
    private PropRenderer?  _propRenderer;

    // ── Framework-thread snapshot ─────────────────────────────────────────────

    private readonly object _lock     = new();
    private          Snapshot _snapshot = new();

    private sealed class Snapshot
    {
        public int     ActorCount  = 0;
        public int     OtCount     = 0;
        public ushort  Zone        = 0;
        public bool    LoggedIn    = false;
        public float   PX, PY, PZ = 0;
        public List<ActorEntry> Actors = new();
        public BrowserWindow.ViewportSnapshot? Viewport;
        public BrowserWindow.ScanSnapshot?    Scan;
        // Prop state
        public int     PropCount   = 0;
        public int     PropsLoaded = 0;
        public string  PropStatus  = "";  // e.g. "1/1 loaded", "loading (0/1)", "error: ..."
    }

    internal sealed class ActorEntry
    {
        public uint   EntityId;
        public string Name    = "";
        public string Kind    = "";
        public float  X, Y, Z;
    }

    // ── In-memory log ring buffer ──────────────────────────────────────────────

    private readonly object        _logLock = new();
    private readonly List<string>  _logRing = new(60);
    private const    int           LogCapacity = 50;

    internal void AppendLog(string line)
    {
        lock (_logLock)
        {
            if (_logRing.Count >= LogCapacity) _logRing.RemoveAt(0);
            _logRing.Add(line);
        }
    }

    // ── Constructor ───────────────────────────────────────────────────────────

    internal StatusApi()
    {
        _listener.Prefixes.Add(Prefix);
        try
        {
            _listener.Start();
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "LocalWorld StatusApi" };
            _thread.Start();
            Plugin.Log.Info($"[LocalWorld] StatusApi listening on {Prefix}");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] StatusApi failed to start: {ex.Message}");
            _thread = new Thread(() => { });
        }
    }

    internal void SetReferences(ActorManager actorManager, BrowserWindow browserWindow, PropManager propManager, PropRenderer propRenderer)
    {
        _actorManager  = actorManager;
        _browserWindow = browserWindow;
        _propManager   = propManager;
        _propRenderer  = propRenderer;
    }

    // ── Framework tick ────────────────────────────────────────────────────────

    internal void Tick()
    {
        try
        {
            var cs = Plugin.ClientState;
            var ot = Plugin.ObjectTable;
            var lp = ot.LocalPlayer;

            var snap = new Snapshot
            {
                ActorCount = _actorManager?.Count ?? -1,
                Zone       = cs.TerritoryType,
                LoggedIn   = cs.IsLoggedIn,
                PX         = lp?.Position.X ?? 0,
                PY         = lp?.Position.Y ?? 0,
                PZ         = lp?.Position.Z ?? 0,
                Viewport   = _browserWindow?.GetViewportSnapshot(),
                Scan       = _browserWindow?.GetScanSnapshot(),
            };

            uint lpId    = lp?.EntityId ?? 0;
            int  otCount = 0;
            foreach (var obj in ot)
            {
                if (obj == null) continue;
                otCount++;
                if (obj.EntityId == lpId) continue;
                snap.Actors.Add(new ActorEntry
                {
                    EntityId = obj.EntityId,
                    Name     = obj.Name.ToString(),
                    Kind     = obj.ObjectKind.ToString(),
                    X        = obj.Position.X,
                    Y        = obj.Position.Y,
                    Z        = obj.Position.Z,
                });
            }
            snap.OtCount = otCount;

            // Prop state
            var props = _propManager?.Props;
            if (props != null && props.Count > 0)
            {
                snap.PropCount = props.Count;
                foreach (var p in props)
                    if (p.IsLoaded && p.LoadError == null) snap.PropsLoaded++;
                var errors = props.Where(p => p.LoadError != null).Select(p => p.LoadError).ToList();
                snap.PropStatus = errors.Count > 0
                    ? $"error: {errors[0]}"
                    : snap.PropsLoaded == snap.PropCount
                        ? $"{snap.PropsLoaded}/{snap.PropCount} loaded"
                        : $"loading ({snap.PropsLoaded}/{snap.PropCount})";
            }
            else
                snap.PropStatus = "none";

            lock (_lock) { _snapshot = snap; }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] StatusApi.Tick threw: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
    }

    // ── HTTP loop ─────────────────────────────────────────────────────────────

    private void Loop()
    {
        while (_running)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch { break; }
            try { Handle(ctx); }
            catch (Exception ex) { Plugin.Log.Error(ex, "[LocalWorld] StatusApi handler threw."); }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        var path  = ctx.Request.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? "/";
        var query = ctx.Request.QueryString;

        string body = path switch
        {
            "/version"               => @"{""version"":""0.1.0"",""loaded"":true,""port"":17776}",
            "/state"                 => BuildState(),
            "/actors"                => BuildActors(),
            "/viewport"              => BuildViewport(),
            "/scan"                  => BuildScan(),
            "/log"                   => BuildLog(),
            "/do/spawn"              => DoSpawn(),
            "/do/despawn"            => DoDespawn(),
            "/do/preview"            => DoPreview(query["id"]),
            "/do/previewpath"        => DoPreviewPath(query["path"] ?? ctx.Request.QueryString["path"] ?? ""),
            "/do/placeprop"          => DoPlaceProp(query["path"] ?? ctx.Request.QueryString["path"] ?? ""),
            "/do/clearprops"         => DoClearProps(),
            "/props"                 => BuildPropsDetail(),
            "/set/bnpc"              => SetBNpc(query["v"]),
            "/mdlpath"               => MdlPath(query["id"]),
            "/game/bnpc/info"        => BNpcInfo(query["id"]),
            "/game/bnpc/scan"        => ScanBNpc(query["type"], query["limit"]),
            "/game/bnpc/monster"     => ScanBNpcByModelType(2, 200),
            "/game/bnpc/demihuman"   => ScanBNpcByModelType(3, 200),
            "/game/bnpc/humanoid"    => ScanBNpcByModelType(1, 200),
            "/game/bnpc/search"      => SearchBNpcByName(query["q"] ?? "", query["limit"]),
            "/game/bnpc/bypath"      => BNpcByPath(query["path"] ?? ""),
            "/game/mdl/exists"       => MdlExists(query["path"] ?? ""),
            "/do/testloop"           => TestLoop(),
            "/do/reflectgd"          => ReflectGd(),
            "/do/bgtest"             => BgTest(),
            "/game/bg/scan"          => BgScan(query["zone"] ?? "", query["cat"] ?? "", query["limit"]),
            "/game/territory/info"   => TerritoryInfo(query["id"]),
            "/game/bg/probe"         => BgProbe(query["prefix"] ?? "", query["limit"]),
            "/game/territory/mdlpaths" => TerritoryMdlPaths(query["id"]),
            "/game/modelchara/peek"  => ModelCharaPeek(query["type"], query["limit"]),
            "/game/mdl/vtxdecl"      => MdlVtxDecl(query["path"] ?? ""),
            "/game/tex/info"         => TexInfo(query["path"] ?? ""),
            _                        => NotFound(),
        };

        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentType     = "application/json; charset=utf-8";
        ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    // ── Endpoint implementations ──────────────────────────────────────────────

    private string BuildState()
    {
        Snapshot s;
        lock (_lock) { s = _snapshot; }
        uint bnpc = _actorManager?.BNpcBaseId ?? 0;
        return $@"{{
  ""version"": ""0.1.0"",
  ""actorCount"": {s.ActorCount},
  ""actorCap"": 50,
  ""bnpcBaseId"": {bnpc},
  ""objectTableCount"": {s.OtCount},
  ""zone"": {s.Zone},
  ""loggedIn"": {s.LoggedIn.ToString().ToLower()},
  ""playerPos"": {{ ""x"": {s.PX:F2}, ""y"": {s.PY:F2}, ""z"": {s.PZ:F2} }},
  ""propCount"": {s.PropCount},
  ""propsLoaded"": {s.PropsLoaded},
  ""propStatus"": ""{Esc(s.PropStatus)}"",
  ""renderer_pipelineReady"": {(_propRenderer?.DbgPipelineReady ?? false).ToString().ToLower()},
  ""renderer_sceneCaptureDone"": {(_propRenderer?.DbgSceneCaptureDone ?? false).ToString().ToLower()},
  ""renderer_inScenePass"": {(_propRenderer?.DbgInScenePass ?? false).ToString().ToLower()},
  ""renderer_heldDsv"": ""0x{_propRenderer?.DbgHeldDsv ?? 0:X}"",
  ""renderer_hookFires"": {_propRenderer?.DbgHookFireCount ?? 0},
  ""renderer_scenePassCount"": {_propRenderer?.DbgScenePassCount ?? 0},
  ""renderer_captureCount"": {_propRenderer?.DbgCaptureCount ?? 0},
  ""renderer_drawCount"": {_propRenderer?.DbgDrawCount ?? 0},
  ""renderer_lastFail"": ""{_propRenderer?.DbgLastFail ?? "unknown"}"",
  ""renderer_depthSrvActive"": {(_propRenderer?.DbgDepthSrvActive ?? false).ToString().ToLower()},
  ""renderer_dsvCandidates"": {_propRenderer?.DbgDsvCandidateCount ?? 0}
}}";
    }

    private string BuildActors()
    {
        Snapshot s;
        lock (_lock) { s = _snapshot; }
        var sb = new StringBuilder();
        sb.Append($@"{{""trackedCount"":{s.ActorCount},""objectTableCount"":{s.OtCount},""objects"":[");
        bool first = true;
        foreach (var a in s.Actors)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append($@"{{""entityId"":{a.EntityId},""name"":""{Esc(a.Name)}"",""kind"":""{a.Kind}"",""pos"":{{""x"":{a.X:F2},""y"":{a.Y:F2},""z"":{a.Z:F2}}}}}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private string BuildViewport()
    {
        Snapshot s;
        lock (_lock) { s = _snapshot; }
        var vp = s.Viewport;
        if (vp == null) return @"{""error"":""viewport not initialized""}";

        return $@"{{
  ""deviceReady"": {vp.DeviceReady.ToString().ToLower()},
  ""srvHandleSet"": {vp.SrvHandleSet.ToString().ToLower()},
  ""loaderRunning"": {vp.LoaderRunning.ToString().ToLower()},
  ""loaderReady"": {vp.LoaderReady.ToString().ToLower()},
  ""loaderError"": {(vp.LoaderError == null ? "null" : $"\"{Esc(vp.LoaderError)}\""  )},
  ""canSpawn"": {vp.CanSpawn.ToString().ToLower()},
  ""spawnButtonBounds"": ""{Esc(vp.SpawnButtonBounds)}"",
  ""currentBnpcId"": {vp.CurrentBnpcId},
  ""modelType"": ""{Esc(vp.ModelType)}"",
  ""currentMdlPath"": ""{Esc(vp.CurrentMdlPath)}""
}}";
    }

    private string BuildScan()
    {
        Snapshot s;
        lock (_lock) { s = _snapshot; }
        var sc = s.Scan;
        if (sc == null) return @"{""error"":""scan state not available""}";
        return $@"{{
  ""scanRunning"": {sc.ScanRunning.ToString().ToLower()},
  ""scanDone"": {sc.ScanDone.ToString().ToLower()},
  ""entriesCount"": {sc.EntriesCount},
  ""filteredCount"": {sc.FilteredCount},
  ""typeFilter"": {sc.TypeFilter},
  ""samplePaths"": [{string.Join(",", sc.SamplePaths.Select(p => $"\"{Esc(p)}\""))}],
  ""dbgHit"": {sc.DbgHit},
  ""dbgNull"": {sc.DbgNull},
  ""dbgEx"": {sc.DbgEx}
}}";
    }

    private string BuildLog()
    {
        List<string> lines;
        lock (_logLock) { lines = new List<string>(_logRing); }
        var sb = new StringBuilder();
        sb.Append(@"{""lines"":[");
        bool first = true;
        foreach (var l in lines)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append($"\"{Esc(l)}\"");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private string DoSpawn()
    {
        try
        {
            if (_actorManager == null) return @"{""error"":""actorManager null""}";
            float px, py, pz;
            lock (_lock) { px = _snapshot.PX; py = _snapshot.PY; pz = _snapshot.PZ; }
            uint actorId = 0; bool ok = false;
            Plugin.Framework.RunOnFrameworkThread(() =>
                ok = _actorManager.SpawnActor(new Vector3(px, py, pz), 0f, out actorId))
                .Wait(TimeSpan.FromSeconds(2));
            return ok
                ? $@"{{""spawned"":true,""actorId"":{actorId},""pos"":{{""x"":{px:F2},""y"":{py:F2},""z"":{pz:F2}}}}}"
                : @"{""spawned"":false,""reason"":""SpawnActor returned false — check dalamud.log""}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string BuildPropsDetail()
    {
        if (_propManager == null) return @"{""error"":""propManager null""}";
        var sb = new System.Text.StringBuilder();
        sb.Append('[');
        bool first = true;
        foreach (var p in _propManager.Props)
        {
            if (!first) sb.Append(',');
            first = false;
            bool hasTexture = p.Meshes.Count > 0 && p.Meshes[0].TexSrv != null;
            sb.Append($@"{{""id"":{p.Id},""path"":""{Esc(p.MdlPath)}"",""isLoaded"":{p.IsLoaded.ToString().ToLower()},""meshCount"":{p.Meshes.Count},""hasTexture"":{hasTexture.ToString().ToLower()},""texDiag"":""{Esc(p.TexDiag)}"",""loadError"":""{Esc(p.LoadError ?? "")}""}}");
        }
        sb.Append(']');
        return sb.ToString();
    }

    private string DoPlaceProp(string path)
    {
        try
        {
            if (_propManager == null) return @"{""error"":""propManager null""}";
            if (string.IsNullOrWhiteSpace(path)) return @"{""error"":""pass ?path=chara/...""}";
            float px, py, pz;
            lock (_lock) { px = _snapshot.PX; py = _snapshot.PY; pz = _snapshot.PZ; }
            uint propId = 0;
            Plugin.Framework.RunOnFrameworkThread(() =>
                propId = _propManager.Place(path, new Vector3(px, py, pz)))
                .Wait(TimeSpan.FromSeconds(2));
            return propId > 0
                ? $@"{{""placed"":true,""propId"":{propId},""path"":""{Esc(path)}"",""pos"":{{""x"":{px:F2},""y"":{py:F2},""z"":{pz:F2}}}}}"
                : @"{""placed"":false,""reason"":""Place returned 0 — cap hit or invalid path""}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string DoClearProps()
    {
        try
        {
            if (_propManager == null) return @"{""error"":""propManager null""}";
            int before = _propManager.Count;
            Plugin.Framework.RunOnFrameworkThread(() => _propManager.RemoveAll())
                .Wait(TimeSpan.FromSeconds(2));
            return $@"{{""cleared"":true,""count"":{before}}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string DoDespawn()
    {
        try
        {
            if (_actorManager == null) return @"{""error"":""actorManager null""}";
            int before = _actorManager.Count;
            Plugin.Framework.RunOnFrameworkThread(() => _actorManager.DespawnAll())
                .Wait(TimeSpan.FromSeconds(2));
            return $@"{{""despawned"":true,""cleared"":{before}}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string DoPreview(string? idStr)
    {
        if (_browserWindow == null) return @"{""error"":""browserWindow null""}";
        if (!uint.TryParse(idStr, out uint id)) return @"{""error"":""pass ?id=<uint>""}";

        // Path resolution happens on background thread inside ModelLoader.
        // TriggerPreview is safe to call from any thread (it only touches managed state).
        string mdlPath = "";
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            if (sheet != null)
            {
                var row = sheet.GetRow(id);
                mdlPath = MdlPathResolver.Resolve(row) ?? "(humanoid — not yet supported)";
            }
        }
        catch { mdlPath = "(lookup failed)"; }

        Plugin.Framework.RunOnFrameworkThread(() => _browserWindow.TriggerPreview(id));
        return $@"{{""triggered"":true,""bnpcId"":{id},""resolvedPath"":""{Esc(mdlPath)}""}}";
    }

    private string DoPreviewPath(string path)
    {
        if (_browserWindow == null) return @"{""error"":""browserWindow null""}";
        if (string.IsNullOrWhiteSpace(path)) return @"{""error"":""pass ?path=chara/...""}";
        Plugin.Framework.RunOnFrameworkThread(() => _browserWindow.TriggerPreviewPath(path));
        return $@"{{""triggered"":true,""path"":""{Esc(path)}""}}";
    }

    private string SetBNpc(string? v)
    {
        if (_actorManager == null) return @"{""error"":""actorManager null""}";
        if (!uint.TryParse(v, out uint id)) return @"{""error"":""pass ?v=<uint>""}";
        _actorManager.BNpcBaseId = id;
        return $@"{{""bnpcBaseId"":{id}}}";
    }

    private string MdlPath(string? idStr)
    {
        if (!uint.TryParse(idStr, out uint id)) return @"{""error"":""pass ?id=<uint>""}";
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            if (sheet == null) return @"{""error"":""BNpcBase sheet unavailable""}";
            var row   = sheet.GetRow(id);
            var mc    = row.ModelChara.Value;
            var path  = MdlPathResolver.Resolve(row);
            return $@"{{
  ""bnpcId"": {id},
  ""modelType"": {mc.Type},
  ""modelTypeName"": ""{MdlPathResolver.ModelTypeName(mc.Type)}"",
  ""model"": {mc.Model},
  ""base"": {mc.Base},
  ""variant"": {mc.Variant},
  ""mdlPath"": {(path == null ? "null" : $"\"{Esc(path)}\"")}
}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string BNpcInfo(string? idStr)
    {
        if (!uint.TryParse(idStr, out uint id)) return @"{""error"":""pass ?id=<uint>""}";
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            if (sheet == null) return @"{""error"":""BNpcBase sheet unavailable""}";
            var row  = sheet.GetRow(id);
            var mc   = row.ModelChara.Value;
            var path = MdlPathResolver.Resolve(row);

            string race = "n/a", clan = "n/a", gender = "n/a";
            int face = 0, hair = 0, bodyType = 0;
            try
            {
                var cust = row.BNpcCustomize.Value;
                race     = cust.Race.Value.Masculine.ToString();
                clan     = cust.Tribe.Value.Masculine.ToString();
                gender   = cust.Gender == 0 ? "Male" : "Female";
                face     = cust.Face;
                hair     = cust.HairStyle;
                bodyType = cust.BodyType;
            }
            catch { }

            return $@"{{
  ""id"": {id},
  ""modelChara"": {{ ""type"": {mc.Type}, ""typeName"": ""{MdlPathResolver.ModelTypeName(mc.Type)}"", ""model"": {mc.Model}, ""base"": {mc.Base}, ""variant"": {mc.Variant} }},
  ""mdlPath"": {(path == null ? "null" : $"\"{Esc(path)}\""  )},
  ""customize"": {{ ""race"": ""{Esc(race)}"", ""clan"": ""{Esc(clan)}"", ""gender"": ""{gender}"", ""face"": {face}, ""hair"": {hair}, ""bodyType"": {bodyType} }}
}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string ScanBNpc(string? typeStr, string? limitStr)
    {
        if (!byte.TryParse(typeStr, out byte type)) return @"{""error"":""pass ?type=1|2|3""}";
        int limit = int.TryParse(limitStr, out int l) ? Math.Clamp(l, 1, 1000) : 200;
        return ScanBNpcByModelType(type, limit);
    }

    private string ScanBNpcByModelType(byte wantType, int limit)
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            if (sheet == null) return @"{""error"":""sheet not available""}";

            var results = new List<(uint id, string path)>();
            foreach (var row in sheet)
            {
                if (results.Count >= limit) break;
                try
                {
                    var mc = row.ModelChara.Value;
                    if (mc.Type != wantType) continue;
                    var path = MdlPathResolver.Resolve(row) ?? "";
                    results.Add((row.RowId, path));
                }
                catch { }
            }

            var sb = new StringBuilder();
            sb.Append($@"{{""type"":{wantType},""typeName"":""{MdlPathResolver.ModelTypeName(wantType)}"",""count"":{results.Count},""entries"":[");
            bool first = true;
            foreach (var (id, path) in results)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append($@"{{""id"":{id},""path"":""{Esc(path)}""}}");
            }
            sb.Append("]}");
            return sb.ToString();
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string SearchBNpcByName(string query, string? limitStr)
    {
        if (string.IsNullOrWhiteSpace(query)) return @"{""error"":""pass ?q=<keyword>""}";
        int limit = int.TryParse(limitStr, out int l) ? Math.Clamp(l, 1, 500) : 50;
        try
        {
            var baseSheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            var nameSheet = Plugin.DataManager.GetExcelSheet<BNpcName>();
            if (baseSheet == null) return @"{""error"":""BNpcBase sheet unavailable""}";

            var results = new List<(uint id, string name, byte type, string path)>();
            foreach (var row in baseSheet)
            {
                if (results.Count >= limit) break;
                try
                {
                    // BNpcName rows share the same row ID as BNpcBase in FFXIV's data
                    string name = "";
                    try { name = nameSheet?.GetRow(row.RowId).Singular.ToString() ?? ""; } catch { }
                    if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    var mc   = row.ModelChara.Value;
                    var path = MdlPathResolver.Resolve(row) ?? "";
                    results.Add((row.RowId, name, mc.Type, path));
                }
                catch { }
            }

            var sb = new StringBuilder();
            sb.Append($@"{{""query"":""{Esc(query)}"",""count"":{results.Count},""entries"":[");
            bool first = true;
            foreach (var (id, name, type, path) in results)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append($@"{{""id"":{id},""name"":""{Esc(name)}"",""type"":{type},""path"":""{Esc(path)}""}}");
            }
            sb.Append("]}");
            return sb.ToString();
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string BNpcByPath(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return @"{""error"":""pass ?path=chara/...""}";
        try
        {
            var baseSheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            var nameSheet = Plugin.DataManager.GetExcelSheet<BNpcName>();
            if (baseSheet == null) return @"{""error"":""BNpcBase sheet unavailable""}";

            var results = new List<(uint id, string name)>();
            foreach (var row in baseSheet)
            {
                try
                {
                    var path = MdlPathResolver.Resolve(row) ?? "";
                    if (!string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase)) continue;
                    string name = "";
                    try { name = nameSheet?.GetRow(row.RowId).Singular.ToString() ?? ""; } catch { }
                    results.Add((row.RowId, name));
                }
                catch { }
            }

            var sb = new StringBuilder();
            sb.Append($@"{{""path"":""{Esc(targetPath)}"",""count"":{results.Count},""entries"":[");
            bool first = true;
            foreach (var (id, name) in results)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append($@"{{""id"":{id},""name"":""{Esc(name)}""}}");
            }
            sb.Append("]}");
            return sb.ToString();
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string MdlExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return @"{""error"":""pass ?path=chara/...""}";
        try
        {
            var file = Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>(path);
            return $@"{{""path"":""{Esc(path)}"",""exists"":{( file != null ? "true" : "false")}}}";
        }
        catch (Exception ex) { return $@"{{""path"":""{Esc(path)}"",""exists"":false,""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string TestLoop()
    {
        string[] paths =
        [
            "chara/monster/m0001/obj/body/b0001/model/m0001b0001.mdl",
            "chara/monster/m0013/obj/body/b0001/model/m0013b0001.mdl",
            "chara/monster/m0025/obj/body/b0001/model/m0025b0001.mdl",
            "chara/monster/m0040/obj/body/b0001/model/m0040b0001.mdl",
            "chara/monster/m0100/obj/body/b0001/model/m0100b0001.mdl",
            "chara/monster/m0300/obj/body/b0001/model/m0300b0001.mdl",
        ];
        var sb = new StringBuilder("[");
        bool first = true;
        foreach (var p in paths)
        {
            if (!first) sb.Append(',');
            first = false;
            try
            {
                var f = Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>(p);
                sb.Append($@"{{""path"":""{Esc(p)}"",""result"":""{(f == null ? "null" : "ok")}""}}");
            }
            catch (Exception ex)
            {
                sb.Append($@"{{""path"":""{Esc(p)}"",""result"":""ex:{Esc(ex.Message)}""}}");
            }
        }
        sb.Append(']');
        return sb.ToString();
    }

    private string MdlVtxDecl(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return @"{""error"":""pass ?path=chara/...""}";
        try
        {
            var f = Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>(path);
            if (f == null) return $@"{{""error"":""file not found: {Esc(path)}""}}";

            var sb = new StringBuilder();
            sb.Append($@"{{""path"":""{Esc(path)}"",""dataLen"":{f.Data?.Length ?? -1},""lodCount"":{f.FileHeader.LodCount}");
            sb.Append($@",""vtxOffset0"":{f.FileHeader.VertexOffset[0]},""idxOffset0"":{f.FileHeader.IndexOffset[0]}");
            sb.Append($@",""vtxBufSize0"":{f.FileHeader.VertexBufferSize[0]},""meshes"":[");

            var lod = f.Lods[0];
            for (int mi = 0; mi < Math.Min((int)lod.MeshCount, 4); mi++)
            {
                int meshIdx = lod.MeshIndex + mi;
                var mesh    = f.Meshes[meshIdx];
                var elems   = f.VertexDeclarations[meshIdx].VertexElements;

                if (mi > 0) sb.Append(',');
                sb.Append($@"{{""mesh"":{mi},""vertCount"":{mesh.VertexCount},""idxCount"":{mesh.IndexCount},""elements"":[");

                bool firstElem = true;
                foreach (var e in elems)
                {
                    if (e.Stream == 255) break; // terminator
                    if (!firstElem) sb.Append(',');
                    firstElem = false;
                    sb.Append($@"{{""usage"":{e.Usage},""type"":{e.Type},""stream"":{e.Stream},""offset"":{e.Offset}}}");
                }
                sb.Append(']');

                // Sample raw bytes for the normal element (usage=3) of first 3 vertices
                foreach (var e in elems)
                {
                    if (e.Usage != 3) continue;
                    sb.Append($@",""normType"":{e.Type},""normSamples"":[");
                    uint vtxBase = f.FileHeader.VertexOffset[0];
                    for (int v = 0; v < Math.Min((int)mesh.VertexCount, 3); v++)
                    {
                        long off = vtxBase + mesh.VertexBufferOffset[e.Stream]
                                           + (long)v * mesh.VertexBufferStride[e.Stream]
                                           + e.Offset;
                        if (v > 0) sb.Append(',');
                        var data = f.Data;
                        sb.Append($@"{{""v"":{v},""b0"":{data[off]},""b1"":{data[off+1]},""b2"":{data[off+2]},""b3"":{data[off+3]}");
                        float hx = (float)System.Buffers.Binary.BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan((int)off,   2));
                        float hy = (float)System.Buffers.Binary.BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan((int)off+2, 2));
                        float hz = (float)System.Buffers.Binary.BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan((int)off+4, 2));
                        float xs = (sbyte)data[off]   / 127f, ys = (sbyte)data[off+1] / 127f, zs = (sbyte)data[off+2] / 127f;
                        sb.Append($@",""halfXYZ"":""{hx:F4},{hy:F4},{hz:F4}"",""snorm8XYZ"":""{xs:F3},{ys:F3},{zs:F3}""");
                        sb.Append($@",""attrOff"":{off},""vbOffset"":{mesh.VertexBufferOffset[e.Stream]},""vbStride"":{mesh.VertexBufferStride[e.Stream]}}}");
                        continue;
                    }
                    sb.Append(']');
                    break;
                }

                // Sample UV element (usage=4) first 3 vertices — shows actual UV coordinate values
                foreach (var e in elems)
                {
                    if (e.Usage != 4) continue;
                    sb.Append($@",""uvUsageIndex"":{e.UsageIndex},""uvType"":{e.Type},""uvStream"":{e.Stream},""uvOffset"":{e.Offset},""uvSamples"":[");
                    uint vtxBase = f.FileHeader.VertexOffset[0];
                    for (int v = 0; v < Math.Min((int)mesh.VertexCount, 8); v++)
                    {
                        long off = vtxBase + mesh.VertexBufferOffset[e.Stream]
                                           + (long)v * mesh.VertexBufferStride[e.Stream]
                                           + e.Offset;
                        if (v > 0) sb.Append(',');
                        var data = f.Data;
                        // Decode as Half2 (first two f16)
                        float u = (float)System.Buffers.Binary.BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan((int)off,   2));
                        float vv = (float)System.Buffers.Binary.BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan((int)off+2, 2));
                        // Also decode as Single2 (first two f32) in case type is 2 or 3
                        float uf = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan((int)off,   4));
                        float vf = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan((int)off+4, 4));
                        sb.Append($@"{{""v"":{v},""halfUV"":""{u:F4},{vv:F4}"",""f32UV"":""{uf:F4},{vf:F4}"",""off"":{off}}}");
                    }
                    sb.Append(']');
                    break; // first UV element only
                }

                // Also dump element list with usageIndex included
                sb.Append($@",""elemsFull"":[");
                bool firstElemFull = true;
                foreach (var e in elems)
                {
                    if (e.Stream == 255) break;
                    if (!firstElemFull) sb.Append(',');
                    firstElemFull = false;
                    sb.Append($@"{{""usage"":{e.Usage},""usageIdx"":{e.UsageIndex},""type"":{e.Type},""stream"":{e.Stream},""offset"":{e.Offset}}}");
                }
                sb.Append(']'); // close elemsFull

                sb.Append('}'); // close mesh object
            }
            sb.Append("]}");
            return sb.ToString();
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string ModelCharaPeek(string? typeStr, string? limitStr)
    {
        byte wantType = byte.TryParse(typeStr, out var t) ? t : (byte)2;
        int  limit    = int.TryParse(limitStr, out var l) ? Math.Clamp(l, 1, 500) : 30;
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<ModelChara>();
            if (sheet == null) return @"{""error"":""sheet unavailable""}";

            var sb = new StringBuilder();
            sb.Append($@"{{""wantType"":{wantType},""entries"":[");
            bool first = true;
            int  count = 0;
            foreach (var row in sheet)
            {
                if (count >= limit) break;
                if (row.Type != wantType) continue;
                if (first) { first = false; } else sb.Append(',');

                string path = wantType == 2
                    ? $"chara/monster/m{row.Model:D4}/obj/body/b{row.Base:D4}/model/m{row.Model:D4}b{row.Base:D4}.mdl"
                    : $"chara/demihuman/d{row.Model:D4}/obj/body/b{row.Base:D4}/model/d{row.Model:D4}b{row.Base:D4}.mdl";

                sb.Append($@"{{""rowId"":{row.RowId},""type"":{row.Type},""model"":{row.Model},""base"":{row.Base},""variant"":{row.Variant},""path"":""{Esc(path)}""}}");
                count++;
            }
            sb.Append("]}");
            return sb.ToString();
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    // Returns the TerritoryType row for a given territory ID (or the current zone if id is blank).
    private string TerritoryInfo(string? idStr)
    {
        try
        {
            ushort id = string.IsNullOrEmpty(idStr)
                ? Plugin.ClientState.TerritoryType
                : ushort.TryParse(idStr, out ushort parsed) ? parsed : Plugin.ClientState.TerritoryType;

            var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRow(id);
            if (row == null) return $@"{{""error"":""row not found"",""id"":{id}}}";

            // The Bg field gives the root bg/ path prefix (e.g. "ffxiv/fst_f1/ind/i4_9")
            string bg = row.Value.Bg.ToString();
            return $@"{{""id"":{id},""name"":""{Esc(row.Value.Name.ToString())}"",""bg"":""{Esc(bg)}"",""bgFull"":""bg/{Esc(bg)}""}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    // Reads a territory's .lvb level file and extracts embedded MDL path strings from the binary.
    private string TerritoryMdlPaths(string? idStr)
    {
        try
        {
            ushort id = string.IsNullOrEmpty(idStr)
                ? Plugin.ClientState.TerritoryType
                : ushort.TryParse(idStr, out ushort parsed) ? parsed : Plugin.ClientState.TerritoryType;

            var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRow(id);
            if (row == null) return $@"{{""error"":""row not found"",""id"":{id}}}";

            string bgBase = row.Value.Bg.ToString(); // e.g. "ffxiv/fst_f1/ind/f1i4/level/f1i4"
            string lvbPath = $"bg/{bgBase}.lvb";

            var luminaGd = Plugin.DataManager.GetType()
                .GetProperty("GameData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                ?.GetValue(Plugin.DataManager) as Lumina.GameData;

            byte[]? data = null;
            try
            {
                var f = luminaGd?.GetFile(lvbPath) ?? Plugin.DataManager.GetFile(lvbPath);
                data = f?.Data;
            }
            catch { }

            if (data == null) return $@"{{""error"":""lvb not found"",""path"":""{Esc(lvbPath)}""}}";

            // Scan binary for any printable ASCII strings >= 8 chars (paths, filenames, etc.)
            var allStrings = new List<string>();
            int i2 = 0;
            while (i2 < data.Length)
            {
                if (data[i2] >= 0x20 && data[i2] < 0x7F)
                {
                    int start = i2;
                    while (i2 < data.Length && data[i2] >= 0x20 && data[i2] < 0x7F) i2++;
                    int len = i2 - start;
                    if (len >= 6)
                        allStrings.Add(System.Text.Encoding.ASCII.GetString(data, start, len));
                }
                else i2++;
            }

            // Also try to read any .lgb files referenced in the .lvb
            var lgbPaths = new List<string>();
            var mdlPaths = new System.Collections.Generic.HashSet<string>();
            foreach (var s in allStrings)
            {
                if (s.EndsWith(".lgb", StringComparison.OrdinalIgnoreCase) && s.StartsWith("bg/"))
                    lgbPaths.Add(s);
                if (s.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && (s.StartsWith("bg/") || s.StartsWith("chara/")))
                    mdlPaths.Add(s);
            }

            // Read each .lgb and extract strings from it too
            foreach (var lgbPath in lgbPaths.Take(10))
            {
                try
                {
                    var lgbFile = luminaGd?.GetFile(lgbPath) ?? Plugin.DataManager.GetFile(lgbPath);
                    if (lgbFile?.Data == null) continue;
                    byte[] lgbData = lgbFile.Data;
                    int j2 = 0;
                    while (j2 < lgbData.Length)
                    {
                        if (lgbData[j2] >= 0x20 && lgbData[j2] < 0x7F)
                        {
                            int start2 = j2;
                            while (j2 < lgbData.Length && lgbData[j2] >= 0x20 && lgbData[j2] < 0x7F) j2++;
                            int len2 = j2 - start2;
                            if (len2 >= 8)
                            {
                                string s2 = System.Text.Encoding.ASCII.GetString(lgbData, start2, len2);
                                if (s2.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && (s2.StartsWith("bg/") || s2.StartsWith("chara/")))
                                    mdlPaths.Add(s2);
                            }
                        }
                        else j2++;
                    }
                }
                catch { }
            }

            var sorted = new List<string>(mdlPaths);
            sorted.Sort();
            var sb = new StringBuilder($"{{\"territory\":{id},\"lvb\":\"{Esc(lvbPath)}\",\"lvbSize\":{data.Length}");
            sb.Append($",\"rawStrings\":[");
            for (int j = 0; j < allStrings.Count; j++) { if (j > 0) sb.Append(','); sb.Append($"\"{Esc(allStrings[j])}\""); }
            sb.Append("],");
            sb.Append($"\"lgbFiles\":[");
            for (int j = 0; j < lgbPaths.Count; j++) { if (j > 0) sb.Append(','); sb.Append($"\"{Esc(lgbPaths[j])}\""); }
            sb.Append("],");
            sb.Append($"\"count\":{sorted.Count},\"paths\":[");
            for (int j = 0; j < sorted.Count; j++) { if (j > 0) sb.Append(','); sb.Append($"\"{Esc(sorted[j])}\""); }
            sb.Append("]}");
            return sb.ToString();
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    // Probe bg/ MDL paths under a given prefix (e.g. "bg/ffxiv/fst_f1/ind/i4_9").
    // Tries many suffix patterns and returns all that exist.
    private string BgProbe(string prefix, string? limitStr)
    {
        if (string.IsNullOrEmpty(prefix)) return @"{""error"":""pass ?prefix=bg/ffxiv/...""}";
        int limit = int.TryParse(limitStr, out int l) ? l : 50;

        var luminaGd = Plugin.DataManager.GetType()
            .GetProperty("GameData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            ?.GetValue(Plugin.DataManager) as Lumina.GameData;

        Lumina.Data.Files.MdlFile? TryGet(string p)
        {
            try { return luminaGd?.GetFile<Lumina.Data.Files.MdlFile>(p) ?? Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>(p); }
            catch { return null; }
        }

        // Derive the short zone code from the last path component (e.g. "i4_9" or "f1_9")
        string last = prefix.TrimEnd('/').Split('/').Last();

        // Suffix patterns to try after the base name
        string[] suffixes = { ".mdl", "_a.mdl", "_b.mdl", "_c.mdl", "_d.mdl",
                               "_a1.mdl", "_a0.mdl", "_b0.mdl", "_b1.mdl",
                               "_a0_fg0.mdl", "_a1_fg0.mdl", "_a0_fg1.mdl" };
        // Common subfolder patterns for bg/ content
        string[] subfolders = { "bgparts/", "bg/", "model/", "", "collision/", "planner/", "nav/" };

        // Also try numeric object IDs within the prefix
        var found = new List<string>();
        using var done = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            try
            {
                // First: try the prefix itself as a bgparts directory with various names
                foreach (var sub in subfolders)
                {
                    for (int n = 1; n <= 200 && found.Count < limit; n++)
                    {
                        string id = $"{last}{n:D4}";
                        foreach (var sfx in suffixes)
                        {
                            string path = $"{prefix.TrimEnd('/')}/{sub}{id}{sfx}";
                            if (TryGet(path) != null) { found.Add(path); break; }
                        }
                    }
                    if (found.Count >= limit) break;
                }
                // Also try flat paths directly under the prefix
                if (found.Count < limit)
                {
                    for (int n = 1; n <= 200 && found.Count < limit; n++)
                    {
                        string id = $"{last}{n:D4}";
                        foreach (var sfx in suffixes)
                        {
                            string path = $"{prefix.TrimEnd('/')}/{id}{sfx}";
                            if (TryGet(path) != null) { found.Add(path); break; }
                        }
                    }
                }
            }
            finally { done.Set(); }
        }) { IsBackground = true, Name = "LocalWorld-BgProbe" };
        t.Start();
        done.Wait(TimeSpan.FromSeconds(30));

        var sb = new StringBuilder($"{{\"prefix\":\"{Esc(prefix)}\",\"count\":{found.Count},\"paths\":[");
        for (int i = 0; i < found.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"\"{Esc(found[i])}\"");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private string BgTest()
    {
        const string testPath = "chara/monster/m0013/obj/body/b0001/model/m0013b0001.mdl";
        string dmResult     = "pending";
        string luminaResult = "pending";

        var luminaGd = Plugin.DataManager.GetType()
            .GetProperty("GameData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            ?.GetValue(Plugin.DataManager) as Lumina.GameData;

        using var done = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            try
            {
                var f = Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>(testPath);
                dmResult = f == null ? "null" : "ok";
            }
            catch (Exception ex) { dmResult = $"ex:{ex.Message}"; }

            try
            {
                var f = luminaGd?.GetFile<Lumina.Data.Files.MdlFile>(testPath);
                luminaResult = f == null ? "null" : (luminaGd == null ? "gdnull" : "ok");
            }
            catch (Exception ex) { luminaResult = $"ex:{ex.Message}"; }

            done.Set();
        }) { IsBackground = true, Name = "LocalWorld-BgTest" };
        t.Start();
        done.Wait(TimeSpan.FromSeconds(5));

        return $@"{{""path"":""{Esc(testPath)}"",""dmResult"":""{Esc(dmResult)}"",""luminaResult"":""{Esc(luminaResult)}""}}";
    }

    // Probe bg/ MDL paths systematically.
    // Zone = ffxiv zone code (e.g. "sea_s1") or "" for all.
    // Cat  = category: "fld", "bdg", "obj", or "" for all.
    private string BgScan(string zone, string cat, string? limitStr)
    {
        int limit = int.TryParse(limitStr, out int l) ? l : 60;

        // Known ARR zone codes → (folder name, short prefix used in file names)
        var zones = new (string folder, string prefix)[]
        {
            ("sea_s1", "s1"), ("fst_f1", "f1"), ("cnt_c1", "c1"),
            ("roc_r1", "r1"), ("cor_m1", "m1"), ("wil_w1", "w1"),
            ("dew_d1", "d1"), ("fst_e1", "e1"),
        };

        // Filter by zone param
        if (!string.IsNullOrEmpty(zone))
            zones = zones.Where(z => z.folder == zone).ToArray();

        // Category sets: (cat letter, folder name, N range)
        var cats = new (string catId, string catFolder, string idLetter, int max)[]
        {
            ("fld", "fld", "f", 60),
            ("bdg", "bdg", "b", 40),
            ("obj", "obj", "o", 80),
        };

        if (!string.IsNullOrEmpty(cat))
            cats = cats.Where(c => c.catId == cat).ToArray();

        // Suffixes commonly used in bgparts file names
        string[] suffixes = { "_a", "_a0_fg0", "_b", "_c", "_d", "_a1_fg0", "_a0", "" };

        var found = new List<string>();
        var luminaGd = Plugin.DataManager.GetType()
            .GetProperty("GameData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            ?.GetValue(Plugin.DataManager) as Lumina.GameData;

        using var done = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            try
            {
                foreach (var (zFolder, zPfx) in zones)
                {
                    foreach (var (catId, catFolder, idLetter, maxId) in cats)
                    {
                        for (int n = 1; n <= maxId && found.Count < limit; n++)
                        {
                            string idStr = $"{zPfx}{idLetter}{n:D4}";
                            string dir   = $"bg/ffxiv/{zFolder}/{catFolder}/{idLetter}{n:D4}/bgparts/";

                            foreach (var sfx in suffixes)
                            {
                                string path = $"{dir}{idStr}{sfx}.mdl";
                                try
                                {
                                    var f = luminaGd?.GetFile<Lumina.Data.Files.MdlFile>(path)
                                         ?? Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>(path);
                                    if (f != null) { found.Add(path); break; }
                                }
                                catch { }
                            }
                        }
                        if (found.Count >= limit) break;
                    }
                    if (found.Count >= limit) break;
                }
            }
            finally { done.Set(); }
        }) { IsBackground = true, Name = "LocalWorld-BgScan" };
        t.Start();
        done.Wait(TimeSpan.FromSeconds(30));

        var sb = new StringBuilder($"{{\"count\":{found.Count},\"zone\":\"{Esc(zone)}\",\"cat\":\"{Esc(cat)}\",\"paths\":[");
        for (int i = 0; i < found.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"\"{Esc(found[i])}\"");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private string ReflectGd()
    {
        try
        {
            // Check what the reflected GameData property returns
            var dm   = Plugin.DataManager;
            var prop = dm.GetType().GetProperty("GameData",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            string propFound   = (prop != null).ToString().ToLower();
            string propType    = prop?.PropertyType.FullName ?? "null";
            var    gdObj       = prop?.GetValue(dm);
            string gdNull      = (gdObj == null).ToString().ToLower();
            string gdTypeName  = gdObj?.GetType().FullName ?? "null";

            // If we have a Lumina.GameData, check Repositories via reflection
            string repoCount = "n/a";
            string repoKeys  = "n/a";
            string testFile  = "n/a";
            if (gdObj is Lumina.GameData gd)
            {
                try { repoCount = gd.Repositories.Count.ToString(); } catch (Exception ex) { repoCount = $"ex:{ex.Message}"; }
                try { repoKeys  = string.Join(",", gd.Repositories.Keys); } catch (Exception ex) { repoKeys = $"ex:{ex.Message}"; }
                // Test GetFile from THIS thread (HTTP listener — known working)
                try
                {
                    var f = gd.GetFile<Lumina.Data.Files.MdlFile>("chara/monster/m0013/obj/body/b0001/model/m0013b0001.mdl");
                    testFile = f == null ? "null" : "ok";
                }
                catch (Exception ex) { testFile = $"ex:{ex.Message}"; }
            }

            // Also test via DataManager.GetFile from this thread
            string dmTestFile = "n/a";
            try
            {
                var f = Plugin.DataManager.GetFile<Lumina.Data.Files.MdlFile>("chara/monster/m0013/obj/body/b0001/model/m0013b0001.mdl");
                dmTestFile = f == null ? "null" : "ok";
            }
            catch (Exception ex) { dmTestFile = $"ex:{ex.Message}"; }

            return $@"{{
  ""propFound"": {propFound},
  ""propType"": ""{Esc(propType)}"",
  ""gdNull"": {gdNull},
  ""gdTypeName"": ""{Esc(gdTypeName)}"",
  ""repoCount"": ""{Esc(repoCount)}"",
  ""repoKeys"": ""{Esc(repoKeys)}"",
  ""reflectedGetFile"": ""{Esc(testFile)}"",
  ""dmGetFile"": ""{Esc(dmTestFile)}""
}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private string TexInfo(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return @"{""error"":""pass ?path=chara/.../x.tex""}";
        try
        {
            var tex = Plugin.DataManager.GetFile<Lumina.Data.Files.TexFile>(path);
            if (tex?.Data == null) return $@"{{""error"":""not found or null data: {Esc(path)}""}}";
            var d = tex.Data;
            if (d.Length < 80) return $@"{{""error"":""data too short: {d.Length} bytes""}}";

            uint fmt        = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
            ushort w        = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(8));
            ushort h        = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(10));
            byte mips       = d[14];
            // LodOffset[3] at bytes 16-27
            uint lod0       = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(16));
            uint lod1       = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(20));
            // OffsetToSurface[13] at bytes 28-79
            uint surf0      = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(28));
            uint surf1      = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(32));
            uint surf2      = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(36));

            // First 8 bytes of image data at surf0 (for sanity check)
            string firstBytes = surf0 < (uint)d.Length
                ? string.Join(",", d.Skip((int)surf0).Take(8).Select(b => b.ToString()))
                : "oob";

            return $@"{{
  ""path"":""{Esc(path)}"",
  ""dataLen"":{d.Length},
  ""fmt"":""0x{fmt:X}"",
  ""width"":{w},
  ""height"":{h},
  ""mips"":{mips},
  ""lod0"":{lod0},
  ""lod1"":{lod1},
  ""surf0"":{surf0},
  ""surf1"":{surf1},
  ""surf2"":{surf2},
  ""imgStartUsed"":{(surf0 == 0 || surf0 >= (uint)d.Length ? 80u : surf0)},
  ""firstBytes"":""{firstBytes}""
}}";
        }
        catch (Exception ex) { return $@"{{""error"":""{Esc(ex.Message)}""}}"; }
    }

    private static string NotFound() => $@"{{
  ""error"": ""not found"",
  ""endpoints"": [
    ""/version"", ""/state"", ""/actors"",
    ""/viewport"", ""/log"",
    ""/do/spawn"", ""/do/despawn"",
    ""/do/preview?id=N"", ""/do/previewpath?path=chara/..."",
    ""/set/bnpc?v=N"",
    ""/mdlpath?id=N"",
    ""/game/bnpc/info?id=N"",
    ""/game/bnpc/scan?type=N&limit=M"",
    ""/game/bnpc/monster"", ""/game/bnpc/demihuman"", ""/game/bnpc/humanoid"",
    ""/game/mdl/exists?path=chara/...""
  ]
}}";

    private static string Esc(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
}
