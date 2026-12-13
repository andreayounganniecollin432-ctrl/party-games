using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FriendScope.Services;
using FriendScope.Windows;

namespace FriendScope;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/fscope";
    private const string AltCommandName = "/friendlist";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IClientState clientState;
    private readonly IFramework framework;
    private readonly IPluginLog log;

    private readonly Configuration configuration;
    private readonly FriendListService friendList;
    private readonly MainWindow mainWindow;
    private readonly WindowSystem windowSystem = new("FriendScope");

    private DateTime? initialRefreshAt;
    private DateTime lastSaveUtc = DateTime.MinValue;
    private bool dirty;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IChatGui chatGui,
        IFramework framework,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.clientState = clientState;
        this.framework = framework;
        this.log = log;

        configuration = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        configuration.LastKnown ??= new Dictionary<ulong, CachedFriend>();
        if (configuration.RefreshIntervalSeconds < 20)
            configuration.RefreshIntervalSeconds = 60;

        var resolver = new GameDataResolver(dataManager);
        friendList = new FriendListService(clientState, objectTable, chatGui, log, configuration, resolver, MarkDirty);
        mainWindow = new MainWindow(configuration, friendList, SaveConfigNow);
        windowSystem.AddWindow(mainWindow);

        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开好友雷达窗口（自动刷新好友当前所在服务器）",
        });
        commandManager.AddHandler(AltCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开好友雷达窗口（/fscope 的别名）",
        });

        pluginInterface.UiBuilder.Draw += windowSystem.Draw;
        pluginInterface.UiBuilder.OpenConfigUi += OpenMainWindow;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainWindow;
        framework.Update += OnFrameworkUpdate;
        clientState.Login += OnLogin;

        // 登录状态下重新加载插件时，等几秒再请求，避免和登录流程抢数据
        if (clientState.IsLoggedIn)
            initialRefreshAt = DateTime.UtcNow.AddSeconds(3);
    }

    private void OnLogin()
    {
        initialRefreshAt = DateTime.UtcNow.AddSeconds(3);
        if (configuration.OpenOnLogin)
            OpenMainWindow();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            var now = DateTime.UtcNow;

            if (initialRefreshAt is { } at && now >= at)
            {
                initialRefreshAt = null;
                friendList.RequestRefresh(true);
            }

            friendList.Tick(mainWindow.IsOpen);

            if (dirty && (now - lastSaveUtc).TotalSeconds >= 30)
                SaveConfigNow();
        }
        catch (Exception ex)
        {
            log.Error(ex, "好友雷达更新循环出错");
        }
    }

    private void OnCommand(string command, string args) => OpenMainWindow();

    private void OpenMainWindow()
    {
        mainWindow.IsOpen = true;
        mainWindow.RequestFocus = true;
        friendList.OnWindowOpened();
    }

    private void MarkDirty() => dirty = true;

    private void SaveConfigNow()
    {
        try
        {
            pluginInterface.SavePluginConfig(configuration);
            dirty = false;
            lastSaveUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "保存好友雷达配置失败");
        }
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        clientState.Login -= OnLogin;
        pluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenMainWindow;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMainWindow;

        commandManager.RemoveHandler(CommandName);
        commandManager.RemoveHandler(AltCommandName);

        SaveConfigNow();
        windowSystem.RemoveAllWindows();
    }
}
