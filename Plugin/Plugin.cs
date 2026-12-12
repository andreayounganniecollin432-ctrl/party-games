using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Interface.ManagedFontAtlas;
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
    private readonly IObjectTable objectTable;
    /// <summary>D3D 渲染层 hook Present 需要用。</summary>
    private readonly IGameInteropProvider interopProvider;

    private readonly Configuration config;
    private readonly WindowSystem windowSystem = new("NameplateSync");
    private readonly StickerManager stickerManager;
    private readonly SyncClient syncClient;
    private readonly NameplateService nameplateService;
    private readonly ConfigWindow configWindow;
    private readonly IFontHandle? italicPlateFontHandle;
    private readonly D3DRenderLayer? d3dRenderLayer;

    private bool lastD3DLayerEnabled;
    private long lastRedrawMs = -16;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        INamePlateGui namePlateGui,
        IObjectTable objectTable,
        IClientState clientState,
        IGameGui gameGui,
        IGameInteropProvider interopProvider,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.namePlateGui = namePlateGui;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.interopProvider = interopProvider;

        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        (config.MyProfile ??= new NameplateProfile()).Migrate();

        // 老版本配置迁移：把明文的旧默认地址换成 WSS
        if (config.Migrate())
            pluginInterface.SavePluginConfig(config);

        var assemblyDir = Path.GetDirectoryName(pluginInterface.AssemblyLocation.FullName) ?? string.Empty;
        italicPlateFontHandle = TryCreateItalicPlateFontHandle(pluginInterface, log);
        stickerManager = new StickerManager(textureProvider, log, assemblyDir);
        CustomPlateRenderer.Log = log;
        CustomPlateRenderer.ResetPlateTextures();
        LoadPlateTextures(textureProvider, log);
        syncClient = new SyncClient(config, log);
        nameplateService = new NameplateService(
            namePlateGui, objectTable, clientState, gameGui,
            stickerManager, syncClient, config, italicPlateFontHandle);

        configWindow = new ConfigWindow(this, config, syncClient, stickerManager, objectTable);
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

        if (clientState.IsLoggedIn && objectTable.LocalPlayer != null)
        {
            config.MyProfile.PlayerKey = NameplateService.GetPlayerKey(objectTable.LocalPlayer);
        }

        syncClient.Start();
    }

    private void OnLogin()
    {
        if (objectTable.LocalPlayer != null)
        {
            config.MyProfile.PlayerKey = NameplateService.GetPlayerKey(objectTable.LocalPlayer);
            _ = syncClient.PublishProfileAsync(config.MyProfile);
        }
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
        SyncD3DLayerState();
        EffectClock.Sample();
        windowSystem.Draw();
        nameplateService.DrawStickersOverlay();
        PumpRedraws();
    }

    private void PumpRedraws()
    {
        if (EffectClock.ElapsedMs - lastRedrawMs < 16)
            return;
        lastRedrawMs = EffectClock.ElapsedMs;

        if (nameplateService.HasAnimatedProfile)
            namePlateGui.RequestRedraw();
    }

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

    private static IFontHandle? TryCreateItalicPlateFontHandle(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        const string italicFontPath = @"C:\Windows\Fonts\ariali.ttf";
        if (!File.Exists(italicFontPath))
        {
            log.Information($"未找到系统斜体字体 {italicFontPath}，自定义铭牌将使用错位斜体兜底方案。");
            return null;
        }

        try
        {
            return pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
            {
                var fontCfg = new SafeFontConfig { SizePx = 22f };
                var font = tk.AddFontFromFile(italicFontPath, in fontCfg);
                try
                {
                    var mergeCfg = new SafeFontConfig { SizePx = 22f, MergeFont = font };
                    tk.AttachExtraGlyphsForDalamudLanguage(in mergeCfg);
                }
                catch (Exception ex)
                {
                    log.Debug($"自定义铭牌字体合并附加语言字形失败: {ex.Message}");
                }
                tk.Font = font;
            }));
        }
        catch (Exception ex)
        {
            log.Warning($"注册自定义铭牌斜体字体失败，将回退至默认字体方案: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        clientState.Login -= OnLogin;
        pluginInterface.UiBuilder.Draw -= OnDraw;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenConfigUi;
        commandManager.RemoveHandler(CommandName);

        d3dRenderLayer?.Dispose();
        windowSystem.RemoveAllWindows();
        nameplateService.Dispose();
        syncClient.Dispose();
        stickerManager.Dispose();
        italicPlateFontHandle?.Dispose();

        CustomPlateRenderer.DisposePlateTextures();
        CustomPlateRenderer.Log = null;
    }
}
