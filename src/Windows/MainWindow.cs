using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

using LocalWorld.World;

using PanacheUI.Components;
using PanacheUI.Core;
using PanacheUI.Layout;
using PanacheUI.Rendering;

using ImTextureID = Dalamud.Bindings.ImGui.ImTextureID;

namespace LocalWorld.Windows;

/// <summary>
/// Main LocalWorld window — PanacheUI surface with actor status and spawn controls.
/// </summary>
public sealed class MainWindow : IDisposable
{
    public bool IsVisible = false;

    // Green accent — rgba(0.3, 0.85, 0.45, 1.0) = #4DD973
    private static readonly PColor Accent    = PColor.FromHex("#4DD973");
    private static readonly PColor AccentRed = PColor.FromHex("#E04848");

    private readonly ActorManager     _actorManager;
    private readonly PropManager      _propManager;
    private readonly BrowserWindow    _browser;
    private readonly IClientState     _clientState;
    private readonly ITextureProvider _texProvider;

    private readonly LayoutEngine _layout   = new();
    private readonly SkiaRenderer _renderer = new();

    private RenderSurface  _surface;
    private TextureManager _textures;
    private Node           _root;

    private int          _surfaceW = 420;
    private int          _surfaceH = 260;
    private ImTextureID? _texHandle;
    private bool         _needsRender = true;

    private Vector2?                     _windowPos;
    private Dictionary<Node, LayoutBox>  _lastLayout = new();
    private Node?                        _btnSpawn;
    private Node?                        _btnClear;
    private Node?                        _btnBrowse;
    private Node?                        _btnCollisions;
    private bool                         _collisionsEnabled; // cached each rebuild

    public MainWindow(ActorManager actorManager, PropManager propManager, BrowserWindow browser, IClientState clientState, ITextureProvider texProvider)
    {
        _actorManager = actorManager;
        _propManager  = propManager;
        _browser      = browser;
        _clientState  = clientState;
        _texProvider  = texProvider;

        _surface  = new RenderSurface(_surfaceW, _surfaceH);
        _textures = new TextureManager(_texProvider);
        _root     = BuildTree(_surfaceW, _surfaceH);
        CacheButtonRefs();
    }

    public void RequestRedraw() => _needsRender = true;

    public void Draw()
    {
        if (!IsVisible) return;

        ImGui.SetNextWindowSize(new Vector2(436, 276), ImGuiCond.FirstUseEver);
        if (_windowPos.HasValue)
            ImGui.SetNextWindowPos(_windowPos.Value, ImGuiCond.Always);

        var flags = ImGuiWindowFlags.NoTitleBar
                  | ImGuiWindowFlags.NoScrollbar
                  | ImGuiWindowFlags.NoScrollWithMouse;

        if (!ImGui.Begin("##localworld_main", ref IsVisible, flags))
        {
            ImGui.End();
            return;
        }

        if (!_windowPos.HasValue)
            _windowPos = ImGui.GetWindowPos();

        var avail = ImGui.GetContentRegionAvail();
        int newW  = Math.Max(100, (int)avail.X);
        int newH  = Math.Max(100, (int)avail.Y);

        bool resized = newW != _surfaceW || newH != _surfaceH;

        if (resized)
        {
            _surfaceW = newW;
            _surfaceH = newH;
            _surface.Dispose();
            _textures.Dispose();
            _surface  = new RenderSurface(_surfaceW, _surfaceH);
            _textures = new TextureManager(_texProvider);
            _needsRender = true;
        }

        if (_needsRender)
        {
            _collisionsEnabled = QueryCollisionsEnabled();
            _root       = BuildTree(_surfaceW, _surfaceH);
            CacheButtonRefs();
            _lastLayout = _layout.Compute(_root, _surfaceW, _surfaceH);
            _renderer.Render(_surface.Canvas, _root, _lastLayout, 0f);
            _texHandle  = _textures.Upload(_surface);
            _needsRender = false;
        }

        if (_texHandle.HasValue)
        {
            var imagePos = ImGui.GetCursorScreenPos();
            ImGui.Image(_texHandle.Value, new Vector2(_surfaceW, _surfaceH));

            // Drag header zone (top 48px)
            if (ImGui.IsItemHovered() && ImGui.GetIO().MouseDelta != Vector2.Zero
             && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                float my = ImGui.GetMousePos().Y - imagePos.Y;
                if (my >= 0 && my < 48)
                    _windowPos = (_windowPos ?? ImGui.GetWindowPos()) + ImGui.GetIO().MouseDelta;
            }

            // ── Overlay buttons (reliable ImGui input, positioned via _lastLayout) ──

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f);

            // Spawn Test Actor
            if (_btnSpawn != null && _lastLayout.TryGetValue(_btnSpawn, out var spawnBox))
            {
                ImGui.SetCursorScreenPos(new Vector2(imagePos.X + spawnBox.X, imagePos.Y + spawnBox.Y));
                ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.15f, 0.55f, 0.25f, 0.01f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.20f, 0.75f, 0.35f, 0.25f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.30f, 0.90f, 0.45f, 0.40f));
                ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(0f, 0f, 0f, 0f));
                if (ImGui.Button("##lw_spawn", new Vector2(spawnBox.Width, spawnBox.Height)))
                {
                    var bnpcId = _browser.SelectedBNpcId;
                    var pos    = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
                    Plugin.Framework.RunOnFrameworkThread(() =>
                    {
                        if (bnpcId != 0) _actorManager.BNpcBaseId = bnpcId;
                        _actorManager.SpawnActor(pos, 0f, out _);
                        _needsRender = true;
                    });
                }
                ImGui.PopStyleColor(4);
            }

            // Clear All
            if (_btnClear != null && _lastLayout.TryGetValue(_btnClear, out var clearBox))
            {
                ImGui.SetCursorScreenPos(new Vector2(imagePos.X + clearBox.X, imagePos.Y + clearBox.Y));
                ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.55f, 0.15f, 0.15f, 0.01f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.75f, 0.20f, 0.20f, 0.25f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.90f, 0.30f, 0.30f, 0.40f));
                ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(0f, 0f, 0f, 0f));
                if (ImGui.Button("##lw_clear", new Vector2(clearBox.Width, clearBox.Height)))
                {
                    Plugin.Framework.RunOnFrameworkThread(() =>
                    {
                        _actorManager.DespawnAll();
                        _propManager.ClearAndSave();
                        _needsRender = true;
                    });
                }
                ImGui.PopStyleColor(4);
            }

            // NPC Browser
            if (_btnBrowse != null && _lastLayout.TryGetValue(_btnBrowse, out var browseBox))
            {
                ImGui.SetCursorScreenPos(new Vector2(imagePos.X + browseBox.X, imagePos.Y + browseBox.Y));
                ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.15f, 0.40f, 0.25f, 0.01f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.20f, 0.55f, 0.35f, 0.25f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.30f, 0.70f, 0.45f, 0.40f));
                ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(0f, 0f, 0f, 0f));
                if (ImGui.Button("##lw_browse", new Vector2(browseBox.Width, browseBox.Height)))
                    _browser.IsVisible = !_browser.IsVisible;
                ImGui.PopStyleColor(4);
            }

            // Collisions toggle
            if (_btnCollisions != null && _lastLayout.TryGetValue(_btnCollisions, out var collBox))
            {
                ImGui.SetCursorScreenPos(new Vector2(imagePos.X + collBox.X, imagePos.Y + collBox.Y));
                if (_collisionsEnabled)
                {
                    ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.10f, 0.50f, 0.20f, 0.01f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.15f, 0.70f, 0.30f, 0.25f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.20f, 0.85f, 0.40f, 0.40f));
                }
                else
                {
                    ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.20f, 0.20f, 0.20f, 0.01f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.35f, 0.35f, 0.35f, 0.25f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.45f, 0.45f, 0.45f, 0.40f));
                }
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0f, 0f, 0f, 0f));
                if (ImGui.Button("##lw_coll", new Vector2(collBox.Width, collBox.Height)))
                {
                    SetCollisions(!_collisionsEnabled);
                    _needsRender = true;
                }
                ImGui.PopStyleColor(4);
            }

            ImGui.PopStyleVar();

            // Close button — top-right overlay
            const float BtnSize = 22f;
            const float BtnPad  = 8f;
            var closePos = new Vector2(imagePos.X + _surfaceW - BtnSize - BtnPad, imagePos.Y + BtnPad);
            ImGui.SetCursorScreenPos(closePos);
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0f,    0f,    0f,    0.30f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.85f, 0.20f, 0.20f, 0.80f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.85f, 0.10f, 0.10f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1f,    1f,    1f,    0.90f));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f);
            if (ImGui.Button("X##lw_close", new Vector2(BtnSize, BtnSize)))
                IsVisible = false;
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar();
        }

        ImGui.End();
    }

    // ── Node tree ────────────────────────────────────────────────────────────

    private Node BuildTree(int w, int h)
    {
        var root = PUI.RootNode(w, h);
        root.AppendChild(BuildHeader());
        root.AppendChild(PUI.SectionDivider(Accent.WithOpacity(0.25f)));
        root.AppendChild(BuildStatusSection());
        root.AppendChild(PUI.SectionDivider(PColor.FromHex("#FFFFFF").WithOpacity(0.05f)));
        root.AppendChild(BuildControlsSection());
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
            s.Padding               = new EdgeSize(12, 18, 8, 18);
            s.Gap                   = 3;
        });

        header.AppendChild(new Node().WithText("Local World").WithStyle(s =>
        {
            s.WidthMode        = SizeMode.Fill;
            s.HeightMode       = SizeMode.Fit;
            s.FontSize         = 20f;
            s.Bold             = true;
            s.Color            = PColor.FromHex("#4DD973");
            s.TextOutlineColor = PColor.FromHex("#000000").WithOpacity(0.7f);
            s.TextOutlineSize  = 1.2f;
        }));

        header.AppendChild(new Node().WithText("Prop Spawner · Phase 1").WithStyle(s =>
        {
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.FontSize   = 9.5f;
            s.Color      = PColor.FromHex("#2E6640");
        }));

        return header;
    }

    private Node BuildStatusSection()
    {
        int  actorCount = _actorManager.Count;
        uint zoneId     = _clientState.TerritoryType;

        var content = new Node().WithStyle(s =>
        {
            s.Flow       = Flow.Vertical;
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.Padding    = new EdgeSize(10, 14);
            s.Gap        = 6;
        });

        content.AppendChild(PUI.SectionLabel("STATUS", Accent));

        content.AppendChild(new Node().WithText($"Actors: {actorCount} / 50").WithStyle(s =>
        {
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.FontSize   = 13f;
            s.Bold       = true;
            s.Color      = actorCount > 0 ? Accent.WithOpacity(0.95f) : Theme.TextMuted;
        }));

        string zoneText = zoneId == 0 ? "Not in game" : $"Zone {zoneId}";
        content.AppendChild(new Node().WithText(zoneText).WithStyle(s =>
        {
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.FontSize   = 11f;
            s.Color      = Theme.TextSubtle;
        }));

        return PUI.SectionWrap(Accent, content);
    }

    private Node BuildControlsSection()
    {
        var content = new Node().WithStyle(s =>
        {
            s.Flow       = Flow.Vertical;
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.Padding    = new EdgeSize(10, 14);
            s.Gap        = 8;
        });

        content.AppendChild(PUI.SectionLabel("CONTROLS", Accent));

        var row = new Node().WithStyle(s =>
        {
            s.Flow       = Flow.Horizontal;
            s.WidthMode  = SizeMode.Fill;
            s.HeightMode = SizeMode.Fit;
            s.Gap        = 8;
        });

        row.AppendChild(PUI.PillButton("btn-spawn",  "Spawn Test Actor", Accent));
        row.AppendChild(PUI.PillButton("btn-clear",  "Clear All",        AccentRed));
        content.AppendChild(row);

        content.AppendChild(PUI.PillButton("btn-browse", "Model Browser", Accent.WithOpacity(0.6f)));

        var collLabel  = _collisionsEnabled ? "Collisions: ON" : "Collisions: OFF";
        var collAccent = _collisionsEnabled
            ? Accent.WithOpacity(0.85f)
            : PColor.FromHex("#666666").WithOpacity(0.85f);
        content.AppendChild(PUI.PillButton("btn-collisions", collLabel, collAccent));

        return PUI.SectionWrap(Accent, content);
    }

    private void CacheButtonRefs()
    {
        _btnSpawn      = _root.FindById("btn-spawn");
        _btnClear      = _root.FindById("btn-clear");
        _btnBrowse     = _root.FindById("btn-browse");
        _btnCollisions = _root.FindById("btn-collisions");
    }

    // ── LocalCollidables IPC helpers ──────────────────────────────────────────

    private bool QueryCollisionsEnabled()
    {
        try
        {
            return Plugin.PluginInterface
                .GetIpcSubscriber<bool>("LocalCollidables.IsEnabled")
                .InvokeFunc();
        }
        catch { return false; }
    }

    private void SetCollisions(bool enabled)
    {
        try
        {
            Plugin.PluginInterface
                .GetIpcSubscriber<bool, object>("LocalCollidables.SetEnabled")
                .InvokeFunc(enabled);
        }
        catch { }
    }

    public void Dispose()
    {
        _surface.Dispose();
        _textures.Dispose();
    }
}
