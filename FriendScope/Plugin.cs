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
    private readonly MiniWindow miniWindow;
    private readonly WindowSystem windowSystem = new("FriendScope");

    private DateTime? initialRefreshAt;
    private DateTime lastSaveUtc = DateTime.MinValue;
    private bool dirty;
    private bool miniSuppressed;
    private bool wasMiniOpen;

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
        mainWindow = new MainWindow(configuration, friendList, SaveConfigNow, ShowMiniWindow);
        miniWindow = new MiniWindow(configuration, friendList, SaveConfigNow, OpenMainWindow, () => friendList.RequestRefresh(true));
        windowSystem.AddWindow(mainWindow);
        windowSystem.AddWindow(miniWindow);

        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开好友雷达窗口；/fscope mini 切换悬浮窗",
        });
        commandManager.AddHandler(AltCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开好友雷达窗口（/fscope 的别名）",
        });

        pluginInterface.UiBuilder.Draw += windowSystem.Draw;
        pluginInterface.UiBuilder.OpenConfigUi += OpenMainUi;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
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

            UpdateWindowVisibility();
            friendList.Tick(mainWindow.IsOpen || miniWindow.IsOpen);

            if (dirty && (now - lastSaveUtc).TotalSeconds >= 30)
                SaveConfigNow();
        }
        catch (Exception ex)
        {
            log.Error(ex, "好友雷达更新循环出错");
        }
    }

    /// <summary>
    /// 主窗口关掉 → 自动留下小悬浮窗；重新打开主窗口 → 收起悬浮窗。
    /// 玩家自己关掉悬浮窗后不会立刻又弹出来，等下次打开主窗口再恢复。
    /// </summary>
    private void UpdateWindowVisibility()
    {
        if (!clientState.IsLoggedIn)
        {
            miniWindow.IsOpen = false;
            wasMiniOpen = false;
            return;
        }

        if (mainWindow.IsOpen)
        {
            miniSuppressed = false;
            if (miniWindow.IsOpen)
                miniWindow.IsOpen = false;
        }
        else if (configuration.ShowMiniWindow)
        {
            if (wasMiniOpen && !miniWindow.IsOpen)
                miniSuppressed = true;

            if (!miniSuppressed && !miniWindow.IsOpen)
            {
                miniWindow.IsOpen = true;
                friendList.OnWindowOpened();
            }
        }
        else if (miniWindow.IsOpen)
        {
            miniWindow.IsOpen = false;
        }

        wasMiniOpen = miniWindow.IsOpen;
    }

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim().ToLowerInvariant();
        if (arg is "mini" or "float" or "悬浮窗")
        {
            ToggleMiniWindow();
            return;
        }

        OpenMainWindow();
    }

    private void OpenMainUi() => OpenMainWindow();

    private void OpenMainWindow(string? focusFriend = null)
    {
        if (!string.IsNullOrEmpty(focusFriend))
            mainWindow.FocusFriend(focusFriend);

        mainWindow.IsOpen = true;
        mainWindow.RequestFocus = true;
        miniWindow.IsOpen = false;
        miniSuppressed = false;
        wasMiniOpen = false;
        friendList.OnWindowOpened();
    }

    private void ShowMiniWindow()
    {
        configuration.ShowMiniWindow = true;
        miniSuppressed = false;
        miniWindow.IsOpen = true;
        mainWindow.IsOpen = false;
        MarkDirty();
    }

    private void ToggleMiniWindow()
    {
        if (miniWindow.IsOpen)
        {
            miniWindow.IsOpen = false;
            miniSuppressed = true;
        }
        else
        {
            ShowMiniWindow();
        }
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
        pluginInterface.UiBuilder.OpenConfigUi -= OpenMainUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;

        commandManager.RemoveHandler(CommandName);
        commandManager.RemoveHandler(AltCommandName);

        SaveConfigNow();
        windowSystem.RemoveAllWindows();
    }
}
