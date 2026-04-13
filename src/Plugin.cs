using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Dalamud.Game.Command;
using Dalamud.Interface.Textures;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

using LocalWorld.Viewport;
using LocalWorld.Windows;
using LocalWorld.World;

namespace LocalWorld;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static IPluginLog             Log             { get; private set; } = null!;
    [PluginService] internal static ICommandManager        CommandManager  { get; private set; } = null!;
    [PluginService] internal static IFramework             Framework       { get; private set; } = null!;
    [PluginService] internal static IClientState           ClientState     { get; private set; } = null!;
    [PluginService] internal static IObjectTable           ObjectTable     { get; private set; } = null!;
    [PluginService] internal static ITextureProvider       TextureProvider { get; private set; } = null!;
    [PluginService] internal static IDataManager           DataManager     { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider   GameInterop     { get; private set; } = null!;

    private const string CommandName = "/localworld";

    private readonly Configuration       config;
    private readonly ActorManager        actorManager;
    private readonly PropManager         propManager;
    private          ushort?             _pendingSceneLoad;
    private readonly PropRenderer        propRenderer;
    private readonly BgPathDatabase      bgDb;
    private readonly HousingFurniturePaths housing;
    private readonly MainWindow          mainWindow;
    private readonly BrowserWindow       browserWindow;
    private readonly StatusApi           statusApi;

    public Plugin()
    {
        config   = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        actorManager = new ActorManager();
        propManager  = new PropManager(config);
        propRenderer = new PropRenderer(GameInterop);
        propRenderer.SetPropManager(propManager);

        // bg/ path browser systems — start loading before constructing BrowserWindow
        bgDb    = new BgPathDatabase(PluginInterface.ConfigDirectory.FullName);
        housing = new HousingFurniturePaths();
        bgDb.StartLoad();
        housing.StartLoad(); // collects sheet data synchronously, then spawns background thread

        browserWindow = new BrowserWindow(actorManager, propManager, TextureProvider, bgDb, housing);
        mainWindow    = new MainWindow(actorManager, propManager, browserWindow, ClientState, TextureProvider);
        statusApi     = new StatusApi();
        statusApi.SetReferences(actorManager, browserWindow, propManager, propRenderer);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "/localworld — Toggle window | /localworld clear — Despawn all props",
        });

        Framework.Update += OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw     += DrawUI;
        PluginInterface.UiBuilder.OpenMainUi += () => mainWindow.IsVisible = true;

        ClientState.TerritoryChanged += OnTerritoryChanged;
        ClientState.Logout           += OnLogout;

        Log.Info("LocalWorld loaded.");
    }

    public void Dispose()
    {
        Framework.Update             -= OnFrameworkUpdate;
        ClientState.TerritoryChanged -= OnTerritoryChanged;
        ClientState.Logout           -= OnLogout;
        PluginInterface.UiBuilder.Draw -= DrawUI;
        CommandManager.RemoveHandler(CommandName);

        mainWindow.Dispose();
        browserWindow.Dispose();
        statusApi.Dispose();

        try { propRenderer.Dispose(); }
        catch (Exception ex) { Log.Error(ex, "[LocalWorld] propRenderer.Dispose threw."); }
        try { propManager.Dispose(); }
        catch (Exception ex) { Log.Error(ex, "[LocalWorld] propManager.Dispose threw."); }
        try { actorManager.Dispose(); }
        catch (Exception ex) { Log.Error(ex, "[LocalWorld] actorManager.Dispose threw."); }
        try { bgDb.Dispose(); }
        catch (Exception ex) { Log.Error(ex, "[LocalWorld] bgDb.Dispose threw."); }

        Log.Info("LocalWorld unloaded.");
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLower())
        {
            case "clear":
                Framework.RunOnFrameworkThread(() => actorManager.DespawnAll());
                break;
            default:
                mainWindow.IsVisible = !mainWindow.IsVisible;
                break;
        }
    }

    private void OnTerritoryChanged(ushort territoryId)
    {
        Framework.RunOnFrameworkThread(() =>
        {
            actorManager.DespawnAll();
            propManager.RemoveAll();
            mainWindow.RequestRedraw();
            browserWindow.OnTerritoryChanged();
            // Record pending auto-load — actual spawn happens in OnFrameworkUpdate
            // once the zone is fully ready (LocalPlayer != null, position != zero).
            _pendingSceneLoad = territoryId;
        });
    }

    private void OnLogout(int type, int code)
    {
        Framework.RunOnFrameworkThread(() =>
        {
            actorManager.DespawnAll();
            propManager.RemoveAll();
        });
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        // Deferred scene auto-load — wait until LocalPlayer is present and positioned.
        // TerritoryChanged fires before the zone is ready; this gate ensures we don't
        // spawn actors into a partially-loaded world.
        var localPlayer = ObjectTable.LocalPlayer;
        if (_pendingSceneLoad.HasValue
            && localPlayer != null
            && localPlayer.Position != System.Numerics.Vector3.Zero)
        {
            var tid = _pendingSceneLoad.Value;
            _pendingSceneLoad = null;
            if (config.AutoLoadScenes)
                LoadSceneForTerritory(tid);
        }

        actorManager.Tick();
        propManager.Tick();
        browserWindow.Tick();
        statusApi.Tick();
    }

    private void LoadSceneForTerritory(ushort territoryId)
    {
        var scene = config.Scenes.FirstOrDefault(s => s.TerritoryId == territoryId);
        if (scene == null || scene.Props.Count == 0) return;

        Log.Info($"[LocalWorld] Auto-loading scene for territory {territoryId}: {scene.Props.Count} prop(s)");
        var batch = scene.Props
            .Where(e => !string.IsNullOrWhiteSpace(e.ModelPath))
            .Select(e => (e.ModelPath, new System.Numerics.Vector3(e.X, e.Y, e.Z), e.Rotation, e.Scale));
        propManager.PlaceBatch(batch);
    }

    private void DrawUI()
    {
        // RenderProps draws world-space props into the saved scene RTV+DSV.
        // Called here (inside Dalamud's Present hook) rather than inside the OMSetRenderTargets
        // hook — AMD RDNA4 crashes on DrawIndexed inside OMSetRT even after Original() returns.
        propRenderer.RenderProps();
        mainWindow.Draw();
        browserWindow.Draw();
    }
}
