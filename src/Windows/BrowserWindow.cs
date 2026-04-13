using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

using System.IO;

using Lumina.Excel.Sheets; // BNpcBase, TerritoryType

using LocalWorld.Viewport;
using LocalWorld.World;

using PanacheUI.Components;
using PanacheUI.Core;
using PanacheUI.Layout;
using PanacheUI.Rendering;

using ImTextureID = Dalamud.Bindings.ImGui.ImTextureID;

namespace LocalWorld.Windows;

/// <summary>
/// Model Browser — scans ModelChara sheet directly, shows all models that have
/// loadable MDL files. Click any entry to preview it in the 3D viewport.
/// </summary>
public sealed class BrowserWindow : IDisposable
{
    public bool IsVisible = false;

    // ── Colors ────────────────────────────────────────────────────────────────

    private static readonly PColor Accent    = PColor.FromHex("#4DD973");
    private static readonly PColor AccentRed = PColor.FromHex("#E04848");
    private static readonly PColor TabActive  = PColor.FromHex("#4DD973");
    private static readonly PColor TabInactive = PColor.FromHex("#2A3830");

    // ── Services ──────────────────────────────────────────────────────────────

    private readonly ActorManager          _actorManager;
    private readonly PropManager           _propManager;
    private readonly ITextureProvider      _texProvider;
    private readonly BgPathDatabase        _bgDb;
    private readonly HousingFurniturePaths _housing;

    // ── PanacheUI canvas ──────────────────────────────────────────────────────

    private readonly LayoutEngine _layout   = new();
    private readonly SkiaRenderer _renderer = new();

    private RenderSurface  _surface;
    private TextureManager _textures;
    private Node           _root;

    private const int SurfaceW  = 420;
    private const int PanacheH  = 115;
    private const int ListH     = 168;
    private const int InfoBarH  = 26;   // explicit height for the info/spawn bar
    private const int ViewportW = SurfaceW;
    private const int ViewportH = 300;
    private const int TotalH    = PanacheH + ListH + InfoBarH + ViewportH + 8;

    private ImTextureID? _panacheHandle;
    private bool         _needsRender = true;
    private Vector2?     _windowPos;

    // ── Hardcoded props (type 4 — static, no scan needed) ────────────────────

    private static readonly ModelEntry[] _staticProps =
    [
        // Real bg/ environment props extracted from zone level files (s1f1, s1f6)
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/s1f1/bgparts/s1f1_t1_rock1.mdl",          0, DisplayName: "Rock (La Noscea)"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/s1f1/bgparts/s1f1_t2_rock1.mdl",          0, DisplayName: "Boulder (La Noscea)"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/common/bgparts/s1f0_t0_rck01.mdl",        0, DisplayName: "Common Rock"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/common/bgparts/s1f0_p1_tre01.mdl",        0, DisplayName: "Tree (La Noscea)"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/common/bgparts/s1f0_p2_tre01.mdl",        0, DisplayName: "Tree B (La Noscea)"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/s1f6/bgparts/s1f6_a1_brl1.mdl",          0, DisplayName: "Barrel"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/s1f6/bgparts/s1f6_a1_box1.mdl",          0, DisplayName: "Crate"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/s1f6/bgparts/s1f6_v3_kobs1.mdl",         0, DisplayName: "Kobold Structure"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/common/bgparts/s1f0_a0_oba03.mdl",       0, DisplayName: "Object A"),
        new(4, 0, 0, "bg/ffxiv/sea_s1/fld/s1f1/bgparts/s1f1_a1_aetd1.mdl",         0, DisplayName: "Aetheryte Disc"),
    ];

    // Node refs for hit-testing
    private Dictionary<Node, LayoutBox> _lastLayout = new();
    private Node? _btnMonster;
    private Node? _btnDemihuman;
    private Node? _btnPropsTab;
    private Node? _btnZone;
    private Node? _btnHousing;
    private Node? _btnSpawn; // kept for null-guard safety; removed from tree

    // ── Model scan ────────────────────────────────────────────────────────────

    private record ModelEntry(byte Type, ushort Model, byte Base, string Path, uint BNpcId, bool SpawnOnly = false, string? DisplayName = null)
    {
        public string Label     => DisplayName ?? $"{(Type == 2 ? "m" : "d")}{Model:D4}  b{Base:D2}{(SpawnOnly ? "  ★" : "")}";
        public string ShortType => Type switch
        {
            2 => "Monster",
            3 => "Demihuman",
            5 => "Zone Prop",
            6 => "Housing",
            _ => "Prop",
        };
    }

    private readonly List<ModelEntry> _entries       = new();
    private readonly List<int>        _filtered      = new();
    private readonly List<int>        _filteredProps  = new(); // indices into _staticProps (type 4)
    private readonly List<ModelEntry> _zoneProps      = new(); // zone-specific bg/ props (type 5)
    private readonly List<int>        _filteredZone   = new();
    private readonly List<ModelEntry> _housingProps   = new(); // housing furniture (type 6)
    private readonly List<int>        _filteredHousing = new();
    private bool                      _bgDbReady;
    private bool                      _housingReady;
    private bool                      _zoneStale;    // true when zone changed while on another tab
    private volatile bool             _scanDone;
    private volatile bool             _scanRunning;
    private int                       _dbgHit, _dbgNull, _dbgEx;
    private int                       _selectedIdx = -1;
    private ModelEntry?               _selected;

    // ── UI state ──────────────────────────────────────────────────────────────

    private byte   _typeFilter = 2;      // 2 = Monster, 3 = Demihuman
    private string _search     = "";

    // ── 3D Viewport ───────────────────────────────────────────────────────────

    private readonly ViewportRenderer _viewport;
    private          ModelLoader?     _activeLoader;

    // ── Constructor ───────────────────────────────────────────────────────────

    public BrowserWindow(ActorManager actorManager, PropManager propManager, ITextureProvider texProvider,
                         BgPathDatabase bgDb, HousingFurniturePaths housing)
    {
        _actorManager = actorManager;
        _propManager  = propManager;
        _texProvider  = texProvider;
        _bgDb         = bgDb;
        _housing      = housing;
        _surface      = new RenderSurface(SurfaceW, PanacheH);
        _textures     = new TextureManager(_texProvider);
        _viewport     = new ViewportRenderer(ViewportW, ViewportH);
        _root         = BuildTree();
        CacheRefs();
        StartScan(); // begin NPC enumeration immediately on plugin load
    }

    // ── Framework tick (called from Plugin.OnFrameworkUpdate) ─────────────────

    public void Tick()
    {
        // Detect when BgPathDatabase finishes loading
        if (!_bgDbReady && _bgDb.IsReady)
        {
            _bgDbReady = true;
            RebuildZoneProps();
            if (_typeFilter == 5) { RebuildFilter(); _needsRender = true; }
        }

        // Detect when HousingFurniturePaths finishes loading
        if (!_housingReady && _housing.IsReady)
        {
            _housingReady = true;
            RebuildHousingProps();
            if (_typeFilter == 6) { RebuildFilter(); _needsRender = true; }
        }

        // Apply deferred zone refresh
        if (_zoneStale && _bgDb.IsReady)
        {
            _zoneStale = false;
            RebuildZoneProps();
            if (_typeFilter == 5) { RebuildFilter(); _needsRender = true; }
        }
    }

    /// <summary>Called by Plugin when the territory changes.</summary>
    public void OnTerritoryChanged()
    {
        if (_bgDb.IsReady)
        {
            RebuildZoneProps();
            if (_typeFilter == 5)
            {
                _selectedIdx = -1;
                _selected    = null;
                RebuildFilter();
                _needsRender = true;
            }
        }
        else
        {
            _zoneStale = true; // will be applied once db is ready
        }
    }

    // ── Draw ──────────────────────────────────────────────────────────────────

    public void Draw()
    {
        if (!IsVisible) return;

        if (_needsRender)
            RebuildFilter();

        if (_windowPos.HasValue)
            ImGui.SetNextWindowPos(_windowPos.Value, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(SurfaceW + 16, TotalH + 36), ImGuiCond.Always);

        var flags = ImGuiWindowFlags.NoTitleBar
                  | ImGuiWindowFlags.NoScrollbar
                  | ImGuiWindowFlags.NoScrollWithMouse
                  | ImGuiWindowFlags.NoResize;

        if (!ImGui.Begin("##localworld_browser", ref IsVisible, flags))
        {
            ImGui.End();
            return;
        }

        if (!_windowPos.HasValue)
            _windowPos = ImGui.GetWindowPos();

        // ── PanacheUI header ──────────────────────────────────────────────────

        if (_needsRender)
        {
            _root       = BuildTree();
            CacheRefs();
            _lastLayout = _layout.Compute(_root, SurfaceW, PanacheH);
            _renderer.Render(_surface.Canvas, _root, _lastLayout, 0f);
            _panacheHandle = _textures.Upload(_surface);
            _needsRender   = false;
        }

        if (_panacheHandle.HasValue)
        {
            var panachePos = ImGui.GetCursorScreenPos();
            ImGui.Image(_panacheHandle.Value, new Vector2(SurfaceW, PanacheH));

            var   mouse   = ImGui.GetMousePos();
            float mx      = mouse.X - panachePos.X;
            float my      = mouse.Y - panachePos.Y;
            bool  hovered = ImGui.IsItemHovered();
            bool  clicked = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);

            // Header drag
            if (hovered && my < 48 && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                _windowPos = (_windowPos ?? ImGui.GetWindowPos()) + ImGui.GetIO().MouseDelta;

            // Type tab hit-testing
            if (clicked)
            {
                if (_btnMonster != null && _lastLayout.TryGetValue(_btnMonster, out var mb)
                 && mx >= mb.X && mx <= mb.Right && my >= mb.Y && my <= mb.Bottom)
                {
                    _typeFilter = 2;
                    _selectedIdx = -1;
                    _selected    = null;
                    _needsRender = true;
                    RebuildFilter();
                }
                else if (_btnDemihuman != null && _lastLayout.TryGetValue(_btnDemihuman, out var db)
                      && mx >= db.X && mx <= db.Right && my >= db.Y && my <= db.Bottom)
                {
                    _typeFilter = 3;
                    _selectedIdx = -1;
                    _selected    = null;
                    _needsRender = true;
                    RebuildFilter();
                }
                else if (_btnPropsTab != null && _lastLayout.TryGetValue(_btnPropsTab, out var ptb)
                      && mx >= ptb.X && mx <= ptb.Right && my >= ptb.Y && my <= ptb.Bottom)
                {
                    _typeFilter = 4;
                    _selectedIdx = -1;
                    _selected    = null;
                    _needsRender = true;
                    RebuildFilter();
                }
                else if (_btnZone != null && _lastLayout.TryGetValue(_btnZone, out var ztb)
                      && mx >= ztb.X && mx <= ztb.Right && my >= ztb.Y && my <= ztb.Bottom)
                {
                    _typeFilter = 5;
                    _selectedIdx = -1;
                    _selected    = null;
                    if (_bgDb.IsReady) RebuildZoneProps();
                    _needsRender = true;
                    RebuildFilter();
                }
                else if (_btnHousing != null && _lastLayout.TryGetValue(_btnHousing, out var htb)
                      && mx >= htb.X && mx <= htb.Right && my >= htb.Y && my <= htb.Bottom)
                {
                    _typeFilter = 6;
                    _selectedIdx = -1;
                    _selected    = null;
                    if (_housing.IsReady) RebuildHousingProps();
                    _needsRender = true;
                    RebuildFilter();
                }
                else if (_btnSpawn != null && _lastLayout.TryGetValue(_btnSpawn, out var sb)
                      && mx >= sb.X && mx <= sb.Right && my >= sb.Y && my <= sb.Bottom)
                {
                    if (_selected != null)
                    {
                        var sel = _selected;
                        var pos = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
                        if (_typeFilter >= 4)
                        {
                            Plugin.Framework.RunOnFrameworkThread(() =>
                                _propManager.Place(sel.Path, pos, 0f, 1f));
                        }
                        else if (sel.BNpcId != 0)
                        {
                            var bnpcId = sel.BNpcId;
                            Plugin.Framework.RunOnFrameworkThread(() =>
                            {
                                _actorManager.BNpcBaseId = bnpcId;
                                _actorManager.SpawnActor(pos, 0f, out _);
                            });
                        }
                    }
                }
            }

            // Close button
            const float BtnSize = 22f;
            const float BtnPad  = 8f;
            var closePos = new Vector2(panachePos.X + SurfaceW - BtnSize - BtnPad, panachePos.Y + BtnPad);
            ImGui.SetCursorScreenPos(closePos);
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0f,    0f,    0f,    0.30f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.85f, 0.20f, 0.20f, 0.80f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.85f, 0.10f, 0.10f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1f,    1f,    1f,    0.90f));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f);
            if (ImGui.Button("X##browser_close", new Vector2(BtnSize, BtnSize)))
                IsVisible = false;
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar();
        }

        // ── Search input ──────────────────────────────────────────────────────

        var winPos = ImGui.GetWindowPos();
        var cursor = new Vector2(winPos.X + 8, winPos.Y + PanacheH + 24);
        ImGui.SetCursorScreenPos(cursor);

        ImGui.PushStyleColor(ImGuiCol.FrameBg,        new Vector4(0.08f, 0.09f, 0.12f, 1f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.11f, 0.13f, 0.17f, 1f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive,  new Vector4(0.11f, 0.13f, 0.17f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Text,           new Vector4(0.85f, 0.95f, 0.85f, 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 3f);
        ImGui.SetNextItemWidth(SurfaceW);
        if (ImGui.InputTextWithHint("##search", "Search models...", ref _search, 64))
            RebuildFilter();
        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar();

        // ── Model list ────────────────────────────────────────────────────────

        ImGui.SetCursorScreenPos(new Vector2(winPos.X + 8, winPos.Y + PanacheH + 24 + 26));

        ImGui.PushStyleColor(ImGuiCol.ChildBg,        new Vector4(0.06f, 0.07f, 0.10f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Header,         new Vector4(0.18f, 0.40f, 0.25f, 1f));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered,  new Vector4(0.22f, 0.50f, 0.30f, 1f));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive,   new Vector4(0.30f, 0.65f, 0.40f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Text,           new Vector4(0.85f, 0.95f, 0.85f, 0.90f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg,    new Vector4(0.04f, 0.05f, 0.08f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab,  new Vector4(0.25f, 0.50f, 0.30f, 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0f, 1f));

        ImGui.BeginChild("##model_list", new Vector2(SurfaceW, ListH - 26), false,
                         ImGuiWindowFlags.None);

        int listCount = _typeFilter switch
        {
            4 => _filteredProps.Count,
            5 => _filteredZone.Count,
            6 => _filteredHousing.Count,
            _ => _filtered.Count,
        };
        ModelEntry GetEntry(int fi) => _typeFilter switch
        {
            4 => _staticProps[_filteredProps[fi]],
            5 => _zoneProps[_filteredZone[fi]],
            6 => _housingProps[_filteredHousing[fi]],
            _ => _entries[_filtered[fi]],
        };

        bool showSpinner = (_typeFilter < 4 && _scanRunning)
                        || (_typeFilter == 5 && !_bgDb.IsReady)
                        || (_typeFilter == 6 && !_housing.IsReady);
        bool showEmpty   = !showSpinner && listCount == 0 && (_typeFilter >= 4 || _scanDone);

        if (showSpinner)
        {
            int    frame   = (int)(ImGui.GetTime() * 8) % 8;
            char   spinner = "|/-\\|/-\\"[frame];
            string msg     = _typeFilter == 5 ? $"  {spinner}  Downloading path list..."
                           : _typeFilter == 6 ? $"  {spinner}  Loading furniture..."
                           : $"  {spinner}  Reading game data...";
            ImGui.SetCursorPosY(ListH / 2f - 10);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.35f, 0.65f, 0.45f, 0.85f));
            ImGui.TextUnformatted(msg);
            ImGui.PopStyleColor();
        }
        else if (showEmpty)
        {
            ImGui.SetCursorPosY(20);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.40f, 0.40f, 0.45f, 0.80f));
            string emptyMsg = _typeFilter == 5 ? "  No props found for this zone"
                            : _typeFilter == 6 ? "  No housing items found"
                            : "  No models found";
            ImGui.TextUnformatted(emptyMsg);
            ImGui.PopStyleColor();
        }
        else
        {

            int clickedIdx = -1;
            for (int fi = 0; fi < listCount; fi++)
            {
                var e   = GetEntry(fi);
                bool sel = fi == _selectedIdx;
                ImGui.PushStyleColor(ImGuiCol.Text,
                    sel ? new Vector4(0.40f, 0.95f, 0.60f, 1f)
                        : new Vector4(0.80f, 0.90f, 0.82f, 0.85f));

                string line = $"  {e.Label}    {e.ShortType}";
                if (ImGui.Selectable(line + $"##m{fi}", sel,
                    ImGuiSelectableFlags.None, new Vector2(0, 18)))
                    clickedIdx = fi;

                ImGui.PopStyleColor();
            }

            if (clickedIdx >= 0)
            {
                _selectedIdx = clickedIdx;
                _selected    = GetEntry(clickedIdx);
                _needsRender = true;
                LoadSelected();
            }
        }

        ImGui.EndChild();
        ImGui.PopStyleColor(7);
        ImGui.PopStyleVar();

        // ── Info bar + action buttons ─────────────────────────────────────────

        bool   isPropTab   = _typeFilter >= 4;
        bool   canSpawnNow = _selected != null && !isPropTab && _selected.BNpcId != 0;
        bool   canPlace    = _selected != null;
        float  infoBarY    = winPos.Y + PanacheH + 24 + ListH + 4;
        float  infoBarX    = winPos.X + 8;
        float  btnH        = 18f;
        float  rightEdge   = winPos.X + SurfaceW;
        float  curBtnX     = rightEdge;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 3f);

        // "Place as Prop" — always visible when any model is selected
        if (canPlace)
        {
            float placeBtnW = isPropTab ? 58f : 90f; // shorter on prop tabs (redundant with Place label)
            string placeLabel = isPropTab ? "Place##prop" : "Place as Prop##prop";
            curBtnX -= placeBtnW;
            ImGui.SetCursorScreenPos(new Vector2(curBtnX, infoBarY - 1));
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.10f, 0.40f, 0.65f, 0.90f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.15f, 0.55f, 0.85f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.20f, 0.70f, 1.00f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1f, 1f, 1f, 1f));
            if (ImGui.Button(placeLabel, new Vector2(placeBtnW, btnH)))
            {
                var sel = _selected!;
                var pos = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
                Plugin.Framework.RunOnFrameworkThread(() =>
                    _propManager.Place(sel.Path, pos, 0f, 1f));
            }
            ImGui.PopStyleColor(4);
            curBtnX -= 4;
        }

        // "Spawn" — only for monster/demihuman with a known BNpcId
        if (canSpawnNow)
        {
            float spawnBtnW = 58f;
            curBtnX -= spawnBtnW;
            ImGui.SetCursorScreenPos(new Vector2(curBtnX, infoBarY - 1));
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.15f, 0.55f, 0.25f, 0.90f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.20f, 0.75f, 0.35f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.30f, 0.90f, 0.45f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1f, 1f, 1f, 1f));
            if (ImGui.Button("Spawn##actor", new Vector2(spawnBtnW, btnH)))
            {
                var bnpcId = _selected!.BNpcId;
                var pos = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
                Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    _actorManager.BNpcBaseId = bnpcId;
                    _actorManager.SpawnActor(pos, 0f, out _);
                });
            }
            ImGui.PopStyleColor(4);
        }

        ImGui.PopStyleVar();

        // Info text (left side)
        ImGui.SetCursorScreenPos(new Vector2(infoBarX, infoBarY));
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.35f, 0.65f, 0.45f, 0.75f));
        float usedBtnW   = rightEdge - curBtnX;
        int   infoMaxCh  = canPlace ? 36 : 60;
        string infoText = _selected != null ? _selected.Path
            : _typeFilter == 5 && _bgDb.IsReady    ? $"{_filteredZone.Count} zone props  —  click to preview"
            : _typeFilter == 6 && _housing.IsReady ? $"{_filteredHousing.Count} items  —  click to place"
            : _scanDone && _typeFilter < 4          ? $"{_filtered.Count} models  —  click to preview"
            : "";
        ImGui.TextUnformatted(infoText.Length > infoMaxCh ? "..." + infoText[^(infoMaxCh - 3)..] : infoText);
        ImGui.PopStyleColor();

        // ── 3D Viewport ───────────────────────────────────────────────────────

        ImGui.SetCursorScreenPos(new Vector2(winPos.X + 8, winPos.Y + PanacheH + 24 + ListH + InfoBarH + 4));

        _viewport.Draw();

        var vpPos = ImGui.GetCursorScreenPos();

        if (_viewport.SrvHandle.HasValue)
        {
            ImGui.Image(_viewport.SrvHandle.Value, new Vector2(ViewportW, ViewportH));

            if (ImGui.IsItemHovered())
            {
                var delta = ImGui.GetIO().MouseDelta;
                if (ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                    _viewport.Camera.OnDrag(delta.X, delta.Y);
                var scroll = ImGui.GetIO().MouseWheel;
                if (scroll != 0)
                    _viewport.Camera.OnScroll(scroll);
            }

            bool   loading   = _activeLoader != null && !_activeLoader.IsReady;
            bool   hasError  = _activeLoader?.Error != null;
            string? overlay  = loading          ? null   // spinner below
                             : hasError        ? "3D preview unavailable for this model"
                             : _selected == null ? "Select a model from the list above"
                             : null;

            if (loading)
            {
                int   frame   = (int)(ImGui.GetTime() * 8) % 8;
                char  spinner = "|/-\\|/-\\"[frame];
                string label  = $"{spinner}  Loading...";
                var   sz      = ImGui.CalcTextSize(label);
                ImGui.SetCursorScreenPos(new Vector2(vpPos.X + ViewportW / 2f - sz.X / 2f,
                                                     vpPos.Y + ViewportH / 2f - sz.Y / 2f));
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.45f, 0.85f, 0.60f, 0.90f));
                ImGui.TextUnformatted(label);
                ImGui.PopStyleColor();
            }
            else if (overlay != null)
            {
                var sz = ImGui.CalcTextSize(overlay);
                ImGui.SetCursorScreenPos(new Vector2(vpPos.X + ViewportW / 2f - sz.X / 2f,
                                                     vpPos.Y + ViewportH / 2f - sz.Y / 2f));
                var color = new Vector4(0.40f, 0.40f, 0.45f, 0.80f);
                ImGui.PushStyleColor(ImGuiCol.Text, color);
                ImGui.TextUnformatted(overlay);
                ImGui.PopStyleColor();
            }
        }

        ImGui.End();
    }

    // ── Scan ──────────────────────────────────────────────────────────────────

    private void StartScan()
    {
        if (_scanRunning || _scanDone) return;
        _scanRunning = true;
        Plugin.Log.Info("[LocalWorld] ModelBrowser: scanning MDL paths...");

        var luminaGd = Plugin.DataManager.GetType()
            .GetProperty("GameData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            ?.GetValue(Plugin.DataManager) as Lumina.GameData;

        // Build BNpcBase lookup: (type, model, base) → bnpcId (ALL entries, no range filter)
        var bnpcLookup = new Dictionary<(byte, ushort, byte), uint>();
        int bnpcMonCount = 0, bnpcDemiCount = 0;
        try
        {
            var bnpcSheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            if (bnpcSheet != null)
                foreach (var row in bnpcSheet)
                {
                    var mc = row.ModelChara.Value;
                    if (mc.Type == 2) bnpcMonCount++;
                    else if (mc.Type == 3) bnpcDemiCount++;
                    else continue;
                    var key = (mc.Type, mc.Model, mc.Base);
                    if (!bnpcLookup.ContainsKey(key))
                        bnpcLookup[key] = row.RowId;
                }
            Plugin.Log.Info($"[LocalWorld] BNpcBase lookup: {bnpcLookup.Count} unique entries " +
                            $"(mon rows={bnpcMonCount}, demi rows={bnpcDemiCount})");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[LocalWorld] BNpcBase lookup failed: {ex.Message}");
        }

        var scanThread = new System.Threading.Thread(() =>
        {
            Lumina.Data.Files.MdlFile? TryGet(string path)
            {
                try   { return luminaGd?.GetFile<Lumina.Data.Files.MdlFile>(path); }
                catch { _dbgEx++; return null; }
            }

            try
            {
                const int MaxPerType = 5;
                var valid        = new List<ModelEntry>();
                int monsterCount = 0;
                int demiCount    = 0;

                if (luminaGd == null)
                {
                    Plugin.Framework.RunOnFrameworkThread(() => { _scanDone = true; _scanRunning = false; });
                    return;
                }

                // Wait for Lumina readiness
                const string Probe = "chara/monster/m0013/obj/body/b0001/model/m0013b0001.mdl";
                int waited = 0;
                while (waited < 20_000 && TryGet(Probe) == null)
                { System.Threading.Thread.Sleep(200); waited += 200; }

                // Brute-force monsters m0001–m0999
                for (int model = 1; model <= 999 && monsterCount < MaxPerType; model++)
                    for (int b = 1; b <= 6 && monsterCount < MaxPerType; b++)
                    {
                        string path = $"chara/monster/m{model:D4}/obj/body/b{b:D4}/model/m{model:D4}b{b:D4}.mdl";
                        if (TryGet(path) != null)
                        {
                            bnpcLookup.TryGetValue((2, (ushort)model, (byte)b), out uint bnpcId);
                            valid.Add(new ModelEntry(2, (ushort)model, (byte)b, path, bnpcId));
                            monsterCount++;
                            _dbgHit++;
                        }
                        else _dbgNull++;
                    }

                // Brute-force demihumans d0001–d0099
                for (int model = 1; model <= 99 && demiCount < MaxPerType; model++)
                    for (int b = 1; b <= 8 && demiCount < MaxPerType; b++)
                    {
                        string path = $"chara/demihuman/d{model:D4}/obj/body/b{b:D4}/model/d{model:D4}b{b:D4}.mdl";
                        if (TryGet(path) != null)
                        {
                            bnpcLookup.TryGetValue((3, (ushort)model, (byte)b), out uint bnpcId);
                            valid.Add(new ModelEntry(3, (ushort)model, (byte)b, path, bnpcId));
                            demiCount++;
                            _dbgHit++;
                        }
                        else _dbgNull++;
                    }

                // Add spawn-only entries from BNpcBase (m1000+ range, no 3D preview)
                // These are real game monsters that CAN be spawned in-world
                var seenPaths = new System.Collections.Generic.HashSet<string>(
                    valid.ConvertAll(e => e.Path));
                int spawnMon = 0, spawnDemi = 0;
                foreach (var kv in bnpcLookup)
                {
                    if (spawnMon >= MaxPerType && spawnDemi >= MaxPerType) break;
                    var (type, model, baseId) = kv.Key;
                    if (type == 2 && spawnMon  >= MaxPerType) continue;
                    if (type == 3 && spawnDemi >= MaxPerType) continue;

                    string folder = type == 2 ? "monster" : "demihuman";
                    string prefix = type == 2 ? "m" : "d";
                    string path   = $"chara/{folder}/{prefix}{model:D4}/obj/body/b{baseId:D4}" +
                                    $"/model/{prefix}{model:D4}b{baseId:D4}.mdl";
                    if (!seenPaths.Add(path)) continue;

                    valid.Add(new ModelEntry(type, model, baseId, path, kv.Value, SpawnOnly: true));
                    if (type == 2) spawnMon++; else spawnDemi++;
                }

                Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    _entries.Clear();
                    _entries.AddRange(valid);
                    _scanDone    = true;
                    _scanRunning = false;
                    _needsRender = true;
                    RebuildFilter();
                    int withBnpc = valid.FindAll(e => e.BNpcId != 0).Count;
                    Plugin.Log.Info($"[LocalWorld] ModelBrowser: {_entries.Count} models, {withBnpc} spawnable " +
                                    $"(hit={_dbgHit} null={_dbgNull} ex={_dbgEx})");
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "[LocalWorld] ModelBrowser scan failed");
                Plugin.Framework.RunOnFrameworkThread(() => { _scanDone = true; _scanRunning = false; });
            }
        }) { IsBackground = true, Name = "LocalWorld-ModelScan" };
        scanThread.Start();
    }

    private void RebuildFilter()
    {
        _filtered.Clear();
        _filteredProps.Clear();
        _filteredZone.Clear();
        _filteredHousing.Clear();

        switch (_typeFilter)
        {
            case 4:
                for (int i = 0; i < _staticProps.Length; i++)
                {
                    var p = _staticProps[i];
                    if (_search.Length > 0 && !p.Label.Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
                    _filteredProps.Add(i);
                }
                if (_selected != null)
                {
                    _selectedIdx = -1;
                    for (int fi = 0; fi < _filteredProps.Count; fi++)
                        if (_staticProps[_filteredProps[fi]].Path == _selected.Path)
                        { _selectedIdx = fi; break; }
                }
                return;

            case 5:
                for (int i = 0; i < _zoneProps.Count; i++)
                {
                    var p = _zoneProps[i];
                    if (_search.Length > 0 && !p.Label.Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
                    _filteredZone.Add(i);
                }
                if (_selected != null)
                {
                    _selectedIdx = -1;
                    for (int fi = 0; fi < _filteredZone.Count; fi++)
                        if (_zoneProps[_filteredZone[fi]].Path == _selected.Path)
                        { _selectedIdx = fi; break; }
                }
                return;

            case 6:
                for (int i = 0; i < _housingProps.Count; i++)
                {
                    var p = _housingProps[i];
                    if (_search.Length > 0 && !p.Label.Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
                    _filteredHousing.Add(i);
                }
                if (_selected != null)
                {
                    _selectedIdx = -1;
                    for (int fi = 0; fi < _filteredHousing.Count; fi++)
                        if (_housingProps[_filteredHousing[fi]].Path == _selected.Path)
                        { _selectedIdx = fi; break; }
                }
                return;
        }

        // Types 2 and 3 (NPC scan entries)
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.Type != _typeFilter) continue;
            if (_search.Length > 0
             && !e.Label.Contains(_search, StringComparison.OrdinalIgnoreCase)
             && !e.ShortType.Contains(_search, StringComparison.OrdinalIgnoreCase))
                continue;
            _filtered.Add(i);
        }
        if (_selected != null)
        {
            _selectedIdx = -1;
            for (int fi = 0; fi < _filtered.Count; fi++)
                if (_entries[_filtered[fi]].Path == _selected.Path)
                { _selectedIdx = fi; break; }
        }
    }

    private void RebuildZoneProps()
    {
        _zoneProps.Clear();
        var tid    = Plugin.ClientState.TerritoryType;
        var prefix = BgPathDatabase.GetBgPrefixForTerritory(tid);
        if (prefix == null) return;

        var paths = _bgDb.GetPathsWithPrefix(prefix);
        foreach (var path in paths)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            _zoneProps.Add(new ModelEntry(5, 0, 0, path, 0, DisplayName: name));
        }
    }

    private void RebuildHousingProps()
    {
        _housingProps.Clear();
        foreach (var e in _housing.IndoorFurniture)
            _housingProps.Add(new ModelEntry(6, 0, 0, e.MdlPath, 0, DisplayName: e.Name));
        foreach (var e in _housing.OutdoorFurniture)
            _housingProps.Add(new ModelEntry(6, 0, 0, e.MdlPath, 0, DisplayName: "(Yard) " + e.Name));
    }

    private void LoadSelected()
    {
        if (_selected == null) return;
        _activeLoader?.Dispose();
        _activeLoader = null;
        _activeLoader = new ModelLoader(_selected.Path, _viewport);
    }

    // ── Spawn helpers ─────────────────────────────────────────────────────────

    // ── Public API for StatusApi ──────────────────────────────────────────────

    public uint SelectedBNpcId => _selected?.BNpcId ?? 0;

    public void TriggerPreviewPath(string mdlPath)
    {
        _activeLoader?.Dispose();
        _activeLoader = new ModelLoader(mdlPath, _viewport);
        _needsRender  = true;
    }

    // Keep old TriggerPreview for StatusApi compatibility
    public void TriggerPreview(uint bnpcId)
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<BNpcBase>();
            if (sheet == null) return;
            var row  = sheet.GetRow(bnpcId);
            var path = MdlPathResolver.Resolve(row);
            if (path != null) TriggerPreviewPath(path);
        }
        catch { }
    }

    public ScanSnapshot GetScanSnapshot() => new()
    {
        ScanRunning   = _scanRunning,
        ScanDone      = _scanDone,
        EntriesCount  = _entries.Count,
        FilteredCount = _filtered.Count,
        TypeFilter    = _typeFilter,
        SamplePaths   = _entries.Count > 0 ? new[] { _entries[0].Path, _entries[Math.Min(10, _entries.Count - 1)].Path } : Array.Empty<string>(),
        DbgHit        = _dbgHit,
        DbgNull       = _dbgNull,
        DbgEx         = _dbgEx,
    };

    public sealed class ScanSnapshot
    {
        public bool     ScanRunning;
        public bool     ScanDone;
        public int      EntriesCount;
        public int      FilteredCount;
        public byte     TypeFilter;
        public string[] SamplePaths = Array.Empty<string>();
        public int      DbgHit;
        public int      DbgNull;
        public int      DbgEx;
    }

    public ViewportSnapshot GetViewportSnapshot()
    {
        string spawnBtnBounds = "null";
        if (_btnSpawn != null && _lastLayout.TryGetValue(_btnSpawn, out var sb))
            spawnBtnBounds = $"x={sb.X:F1} y={sb.Y:F1} r={sb.Right:F1} b={sb.Bottom:F1}";
        return new()
        {
            DeviceReady      = _viewport.IsReady,
            SrvHandleSet     = _viewport.SrvHandle.HasValue,
            LoaderRunning    = _activeLoader != null && !_activeLoader.IsReady,
            LoaderReady      = _activeLoader?.IsReady ?? false,
            LoaderError      = _activeLoader?.Error,
            CurrentMdlPath   = _selected?.Path ?? "",
            CurrentBnpcId    = _selected?.BNpcId ?? 0,
            ModelType        = _selected?.ShortType ?? "",
            CanSpawn         = _selected?.BNpcId != 0,
            SpawnButtonBounds = spawnBtnBounds,
        };
    }

    public sealed class ViewportSnapshot
    {
        public bool    DeviceReady;
        public bool    SrvHandleSet;
        public bool    LoaderRunning;
        public bool    LoaderReady;
        public string? LoaderError;
        public string  CurrentMdlPath = "";
        public uint    CurrentBnpcId;
        public string  ModelType = "";
        public bool    CanSpawn;
        public string  SpawnButtonBounds = "";
    }

    // ── PanacheUI tree ────────────────────────────────────────────────────────

    private Node BuildTree()
    {
        var root = PUI.RootNode(SurfaceW, PanacheH);
        root.AppendChild(BuildHeader());
        root.AppendChild(PUI.SectionDivider(Accent.WithOpacity(0.25f)));
        root.AppendChild(BuildTabsSection());
        return root;
    }

    private static Node BuildHeader()
    {
        var header = new Node().WithId("header").WithStyle(s =>
        {
            s.Flow                  = Flow.Vertical;
            s.WidthMode             = SizeMode.Fill;
            s.HeightMode            = SizeMode.Fit;
            s.BackgroundColor       = PColor.FromHex("#0C2E1A");
            s.BackgroundGradientEnd = Theme.Panel;
            s.Padding               = new EdgeSize(8, 18, 4, 18);
            s.Gap                   = 2;
        });

        header.AppendChild(new Node().WithText("Model Browser").WithStyle(s =>
        {
            s.WidthMode        = SizeMode.Fill;
            s.HeightMode       = SizeMode.Fit;
            s.FontSize         = 18f;
            s.Bold             = true;
            s.Color            = Accent;
            s.TextOutlineColor = PColor.FromHex("#000000").WithOpacity(0.7f);
            s.TextOutlineSize  = 1.2f;
        }));

        header.AppendChild(new Node().WithText("ModelChara browse + 3D preview").WithStyle(s =>
        {
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.FontSize   = 9f;
            s.Color      = PColor.FromHex("#2E6640");
        }));

        return header;
    }

    private Node BuildTabsSection()
    {
        var content = new Node().WithStyle(s =>
        {
            s.Flow       = Flow.Horizontal;
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.Padding    = new EdgeSize(6, 14);
            s.Gap        = 8;
        });

        content.AppendChild(PUI.PillButton("btn-monster",    "Monster",   _typeFilter == 2 ? TabActive : TabInactive));
        content.AppendChild(PUI.PillButton("btn-demihuman", "Demihuman", _typeFilter == 3 ? TabActive : TabInactive));
        content.AppendChild(PUI.PillButton("btn-props-tab", "Props",     _typeFilter == 4 ? TabActive : TabInactive));
        content.AppendChild(PUI.PillButton("btn-zone",      "Zone",      _typeFilter == 5 ? TabActive : TabInactive));
        content.AppendChild(PUI.PillButton("btn-housing",   "Furn",      _typeFilter == 6 ? TabActive : TabInactive));

        return content;
    }

    private void CacheRefs()
    {
        _btnMonster   = _root.FindById("btn-monster");
        _btnDemihuman = _root.FindById("btn-demihuman");
        _btnPropsTab  = _root.FindById("btn-props-tab");
        _btnZone      = _root.FindById("btn-zone");
        _btnHousing   = _root.FindById("btn-housing");
        _btnSpawn     = null; // removed from tree; kept as field for null-guard safety
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _scanRunning = false;
        _activeLoader?.Dispose();
        _viewport.Dispose();
        _surface.Dispose();
        _textures.Dispose();
    }
}
