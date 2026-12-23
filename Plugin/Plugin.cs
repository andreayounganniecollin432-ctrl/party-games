using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using NameplateSync.Effects;
using NameplateSync.Models;
using NameplateSync.Rendering;
using NameplateSync.Rendering.Passes;
using NameplateSync.Services;
using NameplateSync.Windows;

namespace NameplateSync;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/npsync";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly INamePlateGui namePlateGui;
    private readonly IClientState clientState;
    private readonly IPlayerState playerState;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    /// <summary>D3D 渲染层 hook Present 需要用。</summary>
    private readonly IGameInteropProvider interopProvider;

    private readonly Configuration config;
    private readonly WindowSystem windowSystem = new("NameplateSync");
    private readonly StickerManager stickerManager;
    private readonly SyncClient syncClient;
    private readonly NameplateService nameplateService;
    private readonly ConfigWindow configWindow;
    private readonly PlateFontManager plateFontManager;
    private readonly D3DRenderLayer? d3dRenderLayer;

    private bool lastD3DLayerEnabled;
    private long lastRedrawMs = -16;
    private string? lastPublishedLoginKey;
    private string? lastLoggedMismatchKey;

    /// <summary>当前本地角色的稳定 ContentId（未加载时为 0）。</summary>
    public ulong CurrentContentId => playerState.IsLoaded ? playerState.ContentId : 0;

    /// <summary>当前客户端是否处于已登录状态。</summary>
    public bool IsLoggedIn => clientState.IsLoggedIn;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        INamePlateGui namePlateGui,
        IObjectTable objectTable,
        IClientState clientState,
        IPlayerState playerState,
        IGameGui gameGui,
        IGameInteropProvider interopProvider,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.namePlateGui = namePlateGui;
        this.clientState = clientState;
        this.playerState = playerState;
        this.objectTable = objectTable;
        this.log = log;
        this.interopProvider = interopProvider;

        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        (config.MyProfile ??= new NameplateProfile()).Migrate();

        // 老版本配置迁移：把明文的旧默认地址换成 WSS
        if (config.Migrate())
            pluginInterface.SavePluginConfig(config);

        var assemblyDir = Path.GetDirectoryName(pluginInterface.AssemblyLocation.FullName) ?? string.Empty;
        plateFontManager = new PlateFontManager(pluginInterface, log);
        stickerManager = new StickerManager(textureProvider, log, assemblyDir);
        CustomPlateRenderer.Log = log;
        CustomPlateRenderer.ResetPlateTextures();
        LoadPlateTextures(textureProvider, log);
        syncClient = new SyncClient(config, log, GetCurrentLocalPlayerKey);
        nameplateService = new NameplateService(
            namePlateGui, objectTable, clientState, gameGui,
            stickerManager, syncClient, config, plateFontManager, log, GetCurrentLocalPlayerKey);

        configWindow = new ConfigWindow(this, config, syncClient, stickerManager, objectTable, plateFontManager, GetCurrentLocalPlayerKey);
        windowSystem.AddWindow(configWindow);

        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 NameplateSync 玩家 ID 个性化与贴纸同步设置窗口"
        });

        // 先把 D3D 层建出来，再订阅 Draw。
        // 顺序反过来会有隐患：一旦 new D3DRenderLayer 抛异常，
        // 构造函数中断但 OnDraw 已经挂上，之后每帧都会访问 null 字段。
        try
        {
            d3dRenderLayer = new D3DRenderLayer(pluginInterface.UiBuilder, interopProvider, log);
            d3dRenderLayer.Registry.Register(new TestTrianglePass(log));
            lastD3DLayerEnabled = config.EnableD3DLayer;
            if (config.EnableD3DLayer)
            {
                d3dRenderLayer.Start();
            }
        }
        catch (Exception ex)
        {
            // 渲染层初始化失败不该拖垮整个插件：置空即可，SyncD3DLayerState 会跳过
            log.Warning(ex, "D3D11 渲染层初始化失败，本次运行将禁用该功能。");
            d3dRenderLayer = null;
        }

        pluginInterface.UiBuilder.Draw += OnDraw;
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi += OpenConfigUi;
        clientState.Login += OnLogin;
        clientState.Logout += OnLogout;

        if (clientState.IsLoggedIn)
        {
            TryBindOwnerIfEmpty(GetCurrentLocalPlayerKey());
        }

        syncClient.Start();
    }

    /// <summary>
    /// 优先从独立的权威来源 IPlayerState 获取当前本地角色的完整 key（名字@区服）；
    /// 未就绪时回退到 IObjectTable.LocalPlayer（同样经 BuildPlayerKey 校验完整性，绝不返回半截 key）。
    /// </summary>
    private string? GetCurrentLocalPlayerKey()
    {
        if (playerState.IsLoaded)
        {
            var fromState = NameplateService.BuildPlayerKey(
                playerState.CharacterName,
                playerState.HomeWorld.ValueNullable?.Name.ExtractText());
            if (fromState != null)
                return fromState;
        }

        var local = objectTable.LocalPlayer;
        if (local != null)
        {
            return NameplateService.BuildPlayerKey(
                local.Name.TextValue,
                local.HomeWorld.ValueNullable?.Name.ExtractText());
        }

        return null;
    }

    /// <summary>
    /// 仅在 MyProfile.PlayerKey 为空时首次绑定（同步写入 OwnerContentId）；
    /// 若已绑定且匹配当前角色但 OwnerContentId 为 0，则自动补录旧配置；
    /// 若已绑定到其他角色，绝不覆盖，只打一次日志提醒。
    /// 返回 true 表示当前登录角色就是配置所属角色。
    /// </summary>
    private bool TryBindOwnerIfEmpty(string? currentKey)
    {
        if (string.IsNullOrWhiteSpace(currentKey))
            return false;

        if (string.IsNullOrWhiteSpace(config.MyProfile.PlayerKey))
        {
            config.MyProfile.PlayerKey = currentKey;
            if (CurrentContentId != 0)
                config.OwnerContentId = CurrentContentId;
            pluginInterface.SavePluginConfig(config);
            log.Information($"首次绑定本地配置所属角色: {currentKey}");
            return true;
        }

        if (NameplateService.IsProfileOwner(config.MyProfile, currentKey))
        {
            if (config.OwnerContentId == 0 && CurrentContentId != 0)
            {
                config.OwnerContentId = CurrentContentId;
                pluginInterface.SavePluginConfig(config);
                log.Information($"已为配置所属角色 {currentKey} 补录稳定 ContentId。");
            }
            return true;
        }

        if (!string.Equals(lastLoggedMismatchKey, currentKey, StringComparison.OrdinalIgnoreCase))
        {
            lastLoggedMismatchKey = currentKey;
            log.Information($"当前角色 ({currentKey}) 不是配置所属角色 ({config.MyProfile.PlayerKey})，已跳过应用与云端上传。");
        }
        return false;
    }

    /// <summary>
    /// 统一处理登录与每帧延迟加载后的角色身份同步：
    /// 1) 同一 ContentId 改名/转服时自动更新本地 PlayerKey 绑定；
    /// 2) 首次空配置自动绑定；
    /// 3) 匹配当前角色且本次登录尚未上传时仅上传一次（快速路径开销极低）。
    /// </summary>
    private void SyncOwnerIdentity()
    {
        if (!clientState.IsLoggedIn)
            return;

        if (lastPublishedLoginKey != null
            && NameplateService.IsProfileOwner(config.MyProfile, lastPublishedLoginKey))
        {
            return;
        }

        var currentKey = GetCurrentLocalPlayerKey();
        if (currentKey == null)
            return;

        if (NameplateService.IsProfileOwner(config.MyProfile, currentKey))
        {
            if (config.OwnerContentId == 0 && CurrentContentId != 0)
            {
                config.OwnerContentId = CurrentContentId;
                pluginInterface.SavePluginConfig(config);
                log.Information($"已为配置所属角色 {currentKey} 补录稳定 ContentId。");
            }
        }
        else if (config.OwnerContentId != 0
            && CurrentContentId != 0
            && config.OwnerContentId == CurrentContentId)
        {
            var oldKey = config.MyProfile.PlayerKey;
            config.MyProfile.PlayerKey = currentKey;
            pluginInterface.SavePluginConfig(config);
            log.Information($"检测到同一角色改名/转服：{oldKey} → {currentKey}，已自动更新配置绑定");
            lastLoggedMismatchKey = null;
            lastPublishedLoginKey = null;
            namePlateGui.RequestRedraw();
        }

        if (TryBindOwnerIfEmpty(currentKey) && syncClient.IsConnected)
        {
            lastPublishedLoginKey = currentKey;
            _ = syncClient.PublishProfileAsync(config.MyProfile);
        }
    }

    /// <summary>
    /// 供旧版本配置（OwnerContentId == 0）的玩家在改名/转服后经二次确认手动迁移本地配置所属角色。
    /// 仅更新本地绑定并按新 key 上传，不自动删除旧名字的云端记录。
    /// </summary>
    public bool MigrateOwnerToCurrentCharacter()
    {
        if (!clientState.IsLoggedIn)
            return false;

        var currentKey = GetCurrentLocalPlayerKey();
        var contentId = CurrentContentId;
        if (string.IsNullOrWhiteSpace(currentKey) || contentId == 0)
            return false;

        var oldKey = config.MyProfile.PlayerKey;
        config.MyProfile.PlayerKey = currentKey;
        config.OwnerContentId = contentId;
        pluginInterface.SavePluginConfig(config);

        lastLoggedMismatchKey = null;
        lastPublishedLoginKey = syncClient.IsConnected ? currentKey : null;
        log.Information($"已手动迁移配置所属角色：{oldKey} → {currentKey}（ContentId 已绑定）");
        namePlateGui.RequestRedraw();
        _ = syncClient.PublishProfileAsync(config.MyProfile);
        return true;
    }

    private void OnLogin()
    {
        lastPublishedLoginKey = null;
        lastLoggedMismatchKey = null;
        SyncOwnerIdentity();
    }

    private void OnLogout(int type, int code)
    {
        lastPublishedLoginKey = null;
        lastLoggedMismatchKey = null;
    }

    private void OnCommand(string command, string args)
    {
        configWindow.IsOpen = !configWindow.IsOpen;
    }

    private void OpenConfigUi()
    {
        configWindow.IsOpen = true;
    }

    private void OnDraw()
    {
        SyncOwnerIdentity();
        SyncD3DLayerState();
        EffectClock.Sample();
        windowSystem.Draw();
        nameplateService.DrawStickersOverlay();
        PumpRedraws();
    }

    private void PumpRedraws()
    {
        // Dalamud 的 INamePlateGui.RequestRedraw() 会让游戏**全量重算所有名牌**，
        // 官方文档明确说不应每帧调用。原来 16ms（60fps）一次，只要有人开了动画特效
        // 游戏名牌更新路径就被打爆 —— 崩溃栈「OnNamePlateUpdate → 游戏原始函数」正是这条。
        // 降到 100ms（10fps）：文字颜色流动的观感完全够用，游戏重算次数降 6 倍。
        if (EffectClock.ElapsedMs - lastRedrawMs < RedrawIntervalMs)
            return;
        lastRedrawMs = EffectClock.ElapsedMs;

        if (nameplateService.HasAnimatedProfile)
            namePlateGui.RequestRedraw();
    }

    /// <summary>强制重绘的名牌刷新间隔（毫秒）。100ms ≈ 10fps，对文字颜色动画足够。</summary>
    private const int RedrawIntervalMs = 100;

    public void SaveConfig()
    {
        pluginInterface.SavePluginConfig(config);
        SyncD3DLayerState();
    }

    private void SyncD3DLayerState()
    {
        // d3dRenderLayer 可能为 null：
        // 构造函数里 UiBuilder.Draw 的订阅在它创建之前，如果 new D3DRenderLayer 失败，
        // 构造函数中断但 OnDraw 已经挂上，随后每帧都会调到这里。
        if (d3dRenderLayer == null)
            return;

        var desired = config.EnableD3DLayer;
        if (desired == lastD3DLayerEnabled)
            return;

        lastD3DLayerEnabled = desired;
        if (desired)
        {
            d3dRenderLayer.ResetFault();
            d3dRenderLayer.Start();
        }
        else
        {
            d3dRenderLayer.Stop();
        }
    }

    /// <summary>强制刷新一次名牌，让设置改动立即生效（否则静止时可能等到下次更新才看到）。</summary>
    public void RequestNamePlateRedraw() => namePlateGui.RequestRedraw();

    /// <summary>
    /// 加载内置的全部自定义铭牌底板贴图主题（cat-white / purple）。
    /// 加载失败的主题在绘制时会自动回退到程序化多边形绘制。
    /// </summary>
    private static void LoadPlateTextures(ITextureProvider textureProvider, IPluginLog log)
    {
        var assembly = Assembly.GetExecutingAssembly();
        _ = Task.Run(async () =>
        {
            foreach (var theme in CustomPlateRenderer.PlateThemes)
            {
                try
                {
                    using var stream = assembly.GetManifestResourceStream(theme.ResourceName);
                    if (stream == null)
                    {
                        log.Warning($"未找到内置铭牌底板贴图 {theme.ResourceName}（主题 {theme.Id}），将回退到程序化绘制。");
                        continue;
                    }

                    using var ms = new MemoryStream();
                    await stream.CopyToAsync(ms);
                    var tex = await textureProvider.CreateFromImageAsync(ms.ToArray());
                    CustomPlateRenderer.SetPlateTexture(theme.Id, tex);
                }
                catch (Exception ex)
                {
                    log.Warning($"加载铭牌底板贴图 {theme.ResourceName} 失败，将回退到程序化绘制: {ex.Message}");
                }
            }
        });
    }

    public void RequestNameplateRedraw()
    {
        namePlateGui.RequestRedraw();
    }

    public void Dispose()
    {
        clientState.Login -= OnLogin;
        clientState.Logout -= OnLogout;
        pluginInterface.UiBuilder.Draw -= OnDraw;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenConfigUi;
        commandManager.RemoveHandler(CommandName);

        d3dRenderLayer?.Dispose();
        windowSystem.RemoveAllWindows();
        nameplateService.Dispose();
        syncClient.Dispose();
        stickerManager.Dispose();
        plateFontManager.Dispose();

        CustomPlateRenderer.DisposePlateTextures();
        CustomPlateRenderer.Log = null;
    }
}
