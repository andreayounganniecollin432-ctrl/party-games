using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace NameplateSync.Services;

/// <summary>
/// 自定义铭牌字体管理器：
/// 1) 从程序集内嵌资源通过内存字节数组加载 8 款开源 TTF 字体（7 款拉丁 + 1 款子集化中文圆体）；
/// 2) 保留系统斜体 C:\Windows\Fonts\ariali.ttf 作为兜底；
/// 3) 扫描插件配置目录 fonts\*.ttf 支持用户自定义字体（启动时扫描 + 打开配置窗口/手动刷新时增量扫描）；
/// 4) 提供启动汇总日志、首次查询诊断日志与 UI 可视化诊断数据。
/// </summary>
public sealed class PlateFontManager : IDisposable
{
    public const string DefaultFontId = "system-arial-italic";
    public const string SystemArialItalicId = "system-arial-italic";
    private const string SystemArialItalicPath = @"C:\Windows\Fonts\ariali.ttf";
    private const float AtlasFontSizePx = 26f;

    // 仅含拉丁字形的字体显式限定 GlyphRanges（Basic Latin + Latin-1/Extended + 常用标点，0 结尾），
    // 避免与 AttachExtraGlyphsForDalamudLanguage 叠加把 9 份完整 CJK 塞进同一张 FontAtlas 导致图集爆掉；
    // 中文字符统一由 CustomPlateRenderer 逐 Rune 回退到 UiBuilder.DefaultFont。
    private static readonly ushort[] LatinGlyphRanges =
    [
        0x0020, 0x024F,
        0x2000, 0x206F,
        0,
    ];

    public sealed record PlateFontOption(
        string Id,
        string Label,
        bool IsInherentlyItalic,
        bool IsUserFont);

    public sealed record FontDiagnosticInfo(
        string Id,
        string Label,
        bool Available,
        string? LoadExceptionMessage,
        bool TryLockOk,
        bool ImFontIsNull,
        bool ImFontIsLoaded,
        bool CanRenderAscii,
        bool CanRenderCjk);

    private sealed record BuiltinFontSpec(
        string Id,
        string Label,
        string ResourceName,
        bool IsInherentlyItalic,
        bool IncludesCjk);

    private static readonly BuiltinFontSpec[] BuiltinFonts =
    [
        new("builtin-lato-italic", "经典斜体 (Lato)", "plate-lato-italic.ttf", true, false),
        new("builtin-orbitron", "科幻霓虹 (Orbitron)", "plate-orbitron.ttf", false, false),
        new("builtin-rajdhani", "紧凑窄体 (Rajdhani)", "plate-rajdhani.ttf", false, false),
        new("builtin-baloo2", "软萌粗圆 (Baloo 2)", "plate-baloo2.ttf", false, false),
        new("builtin-fredoka", "奶糖圆体 (Fredoka)", "plate-fredoka.ttf", false, false),
        new("builtin-quicksand", "轻盈圆润 (Quicksand)", "plate-quicksand.ttf", false, false),
        new("builtin-comicneue", "可爱手写 (Comic Neue)", "plate-comicneue.ttf", false, false),
        // 唯一含中文字形的内置字体：已子集化到 GB2312 一级字库 3755 字，1.03MB。
        // GlyphRanges 留 null，按 Dalamud 规则会自动加载 TTF 内全部 UCS-2 字形（含全部 3755 汉字）。
        new("builtin-mplus-rounded", "中文圆体 (M PLUS Rounded)", "plate-mplus-rounded.ttf", false, true),
    ];

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IPluginLog log;
    private readonly object syncLock = new();
    private readonly List<PlateFontOption> options = [];
    private readonly Dictionary<string, (IFontHandle Handle, PlateFontOption Option)> handles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> loggedHandleStates =
        new(StringComparer.OrdinalIgnoreCase);

    private bool disposed;

    public string UserFontsDirectory { get; }

    public IReadOnlyList<PlateFontOption> Options
    {
        get
        {
            lock (syncLock)
            {
                return options.ToArray();
            }
        }
    }

    public PlateFontManager(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.log = log;

        UserFontsDirectory = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "fonts");

        // 字体系统是「锦上添花」的功能：任何一步失败都只能降级，绝不能拖垮整个插件。
        // 之前 BuildFontsOnNextFrame() 直接在构造函数里裸调，一旦 FontAtlas 时序不对就抛异常，
        // 导致 Failed to create NameplateSync.Plugin、插件直接加载不出来。
        try
        {
            // 批量注册多个字体句柄时暂停自动重建，全部注册完毕后再统一触发一次图集构建
            using (pluginInterface.UiBuilder.FontAtlas.SuppressAutoRebuild())
            {
                LoadBuiltinFonts();
                LoadSystemFallbackFont();
                RefreshUserFontsCore();
            }

            pluginInterface.UiBuilder.FontAtlas.BuildFontsOnNextFrame();
            ScheduleStartupSummaryLog();
        }
        catch (Exception ex)
        {
            log.Warning(ex, "字体系统初始化失败，本次运行将只使用游戏默认字体。");
        }
    }

    /// <summary>
    /// 按 fontId 获取对应字体句柄；若未找到或加载失败，按 内置默认 → 系统斜体 → null 逐级回退。
    /// 首次请求或状态变化时输出一次诊断日志（不刷屏）。
    /// </summary>
    public IFontHandle? GetFontHandle(string? fontId, out bool isInherentlyItalic)
    {
        lock (syncLock)
        {
            if (disposed)
            {
                isInherentlyItalic = false;
                return null;
            }

            string requestedId = fontId?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                bool found = handles.TryGetValue(requestedId, out var chosen);
                LogGetFontDiagnosticOnce(requestedId, found, found ? chosen.Handle : null);

                if (found && chosen.Handle is { Available: true, LoadException: null })
                {
                    isInherentlyItalic = chosen.Option.IsInherentlyItalic;
                    return chosen.Handle;
                }
            }

            if (handles.TryGetValue(DefaultFontId, out var fallbackBuiltin)
                && fallbackBuiltin.Handle is { Available: true, LoadException: null })
            {
                isInherentlyItalic = fallbackBuiltin.Option.IsInherentlyItalic;
                return fallbackBuiltin.Handle;
            }

            if (handles.TryGetValue(SystemArialItalicId, out var fallbackSystem)
                && fallbackSystem.Handle is { Available: true, LoadException: null })
            {
                isInherentlyItalic = fallbackSystem.Option.IsInherentlyItalic;
                return fallbackSystem.Handle;
            }

            isInherentlyItalic = false;
            return null;
        }
    }

    /// <summary>
    /// 返回 UI 下拉列表的状态后缀：正常返回空串，未就绪或失败返回状态标记。
    /// </summary>
    public string GetOptionStatusTag(string fontId)
    {
        lock (syncLock)
        {
            if (disposed || !handles.TryGetValue(fontId, out var entry))
                return " [未注册]";

            if (entry.Handle.LoadException != null)
                return " [加载失败]";

            return entry.Handle.Available ? string.Empty : " [未就绪]";
        }
    }

    /// <summary>
    /// 手动请求重建字体图集（供诊断面板使用）。
    /// </summary>
    public void RequestAtlasRebuild()
    {
        if (disposed)
            return;
        pluginInterface.UiBuilder.FontAtlas.BuildFontsOnNextFrame();
    }

    /// <summary>
    /// 收集所有已注册字体的实时诊断状态（Available / LoadException / TryLock / ABC / 珊瑚）。
    /// 仅在打开「字体诊断」面板时调用。
    /// </summary>
    public IReadOnlyList<FontDiagnosticInfo> GetDiagnostics()
    {
        lock (syncLock)
        {
            if (disposed)
                return [];

            var result = new List<FontDiagnosticInfo>(options.Count);
            foreach (var opt in options)
            {
                if (!handles.TryGetValue(opt.Id, out var entry))
                {
                    result.Add(new FontDiagnosticInfo(
                        opt.Id, opt.Label, false, "Handle 未注册", false, true, false, false, false));
                    continue;
                }

                var h = entry.Handle;
                bool available = h.Available;
                string? err = h.LoadException?.Message;
                bool lockOk = false;
                bool isNull = true;
                bool isLoaded = false;
                bool canAscii = false;
                bool canCjk = false;

                if (available && err == null)
                {
                    try
                    {
                        using var locked = h.TryLock(out _);
                        if (locked != null)
                        {
                            lockOk = true;
                            var imFont = locked.ImFont;
                            isNull = imFont.IsNull;
                            if (!isNull)
                            {
                                isLoaded = imFont.IsLoaded();
                                if (isLoaded)
                                {
                                    canAscii = CanRenderSample(imFont, "ABC");
                                    canCjk = CanRenderSample(imFont, "珊瑚");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        err = ex.Message;
                    }
                }

                result.Add(new FontDiagnosticInfo(
                    opt.Id, opt.Label, available, err, lockOk, isNull, isLoaded, canAscii, canCjk));
            }

            return result;
        }
    }

    /// <summary>
    /// 增量扫描用户字体目录（pluginConfigs\NameplateSync\fonts\*.ttf），仅追加新发现的字体，
    /// 不销毁已在使用的句柄，确保绘制线程安全。
    /// </summary>
    public void RefreshUserFonts()
    {
        lock (syncLock)
        {
            if (disposed)
                return;

            int added;
            using (pluginInterface.UiBuilder.FontAtlas.SuppressAutoRebuild())
            {
                added = RefreshUserFontsCore();
            }

            if (added > 0)
                pluginInterface.UiBuilder.FontAtlas.BuildFontsOnNextFrame();
        }
    }

    private int RefreshUserFontsCore()
    {
        int added = 0;
        try
        {
            if (!Directory.Exists(UserFontsDirectory))
                return 0;

            var files = Directory.GetFiles(UserFontsDirectory, "*.ttf", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (var fullPath in files)
            {
                var fileName = Path.GetFileName(fullPath);
                if (string.IsNullOrWhiteSpace(fileName))
                    continue;

                string id = $"user:{fileName}";
                if (handles.ContainsKey(id))
                    continue;

                // 用户字体可能包含中文，GlyphRanges 留 null 以加载 TTF 内全部 UCS-2 字形
                var handle = TryCreateFileFontHandle(fullPath, fileName, glyphRanges: null);
                if (handle == null)
                    continue;

                string label = $"自定义: {Path.GetFileNameWithoutExtension(fileName)}";
                var option = new PlateFontOption(id, label, false, true);
                handles[id] = (handle, option);
                options.Add(option);
                added++;
            }
        }
        catch (Exception ex)
        {
            log.Warning($"[PlateFontManager] 扫描用户自定义字体目录 {UserFontsDirectory} 失败: {ex.Message}");
        }

        return added;
    }

    private void LoadBuiltinFonts()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var spec in BuiltinFonts)
        {
            try
            {
                using var stream = assembly.GetManifestResourceStream(spec.ResourceName);
                if (stream == null)
                {
                    log.Warning($"[PlateFontManager] 未找到内嵌铭牌字体资源 {spec.ResourceName}，已跳过。");
                    continue;
                }

                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var fontBytes = ms.ToArray();
                if (fontBytes.Length < 64)
                {
                    log.Warning($"[PlateFontManager] 内嵌铭牌字体资源 {spec.ResourceName} 内容异常（{fontBytes.Length} bytes），已跳过。");
                    continue;
                }

                // 拉丁字体限定 LatinGlyphRanges 保持图集轻量；
                // 中文圆体（IncludesCjk=true）保持 GlyphRanges=null，加载 TTF 内全部 UCS-2 字形（3755 汉字）。
                // 不再对每个字体叠加 AttachExtraGlyphsForDalamudLanguage，避免 9 份完整 CJK 撑爆图集。
                ushort[]? ranges = spec.IncludesCjk ? null : LatinGlyphRanges;

                var handle = pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
                {
                    var fontCfg = new SafeFontConfig
                    {
                        SizePx = AtlasFontSizePx,
                        GlyphRanges = ranges,
                    };
                    var font = tk.AddFontFromMemory(fontBytes.AsSpan(), in fontCfg, spec.ResourceName);
                    tk.Font = font;
                }));

                var option = new PlateFontOption(spec.Id, spec.Label, spec.IsInherentlyItalic, false);
                handles[spec.Id] = (handle, option);
                options.Add(option);
            }
            catch (Exception ex)
            {
                log.Warning($"[PlateFontManager] 加载内嵌铭牌字体 {spec.ResourceName} 失败，已跳过: {ex.Message}");
            }
        }
    }

    private void LoadSystemFallbackFont()
    {
        if (!File.Exists(SystemArialItalicPath))
        {
            log.Information($"[PlateFontManager] 未找到系统斜体字体 {SystemArialItalicPath}，跳过注册。");
            return;
        }

        var handle = TryCreateFileFontHandle(SystemArialItalicPath, "ariali.ttf", LatinGlyphRanges);
        if (handle == null)
            return;

        var option = new PlateFontOption(SystemArialItalicId, "系统斜体 (Arial Italic)", true, false);
        handles[SystemArialItalicId] = (handle, option);
        options.Add(option);
    }

    private IFontHandle? TryCreateFileFontHandle(string fullPath, string debugTag, ushort[]? glyphRanges)
    {
        try
        {
            return pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
            {
                var fontCfg = new SafeFontConfig
                {
                    SizePx = AtlasFontSizePx,
                    GlyphRanges = glyphRanges,
                };
                var font = tk.AddFontFromFile(fullPath, in fontCfg);
                tk.Font = font;
            }));
        }
        catch (Exception ex)
        {
            log.Warning($"[PlateFontManager] 注册铭牌字体 {debugTag} ({fullPath}) 失败: {ex.Message}");
            return null;
        }
    }

    private void ScheduleStartupSummaryLog()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // 等待图集异步构建完成（最多等 5 秒），再打印一次各内置字体的 Available/异常汇总
                var buildTask = pluginInterface.UiBuilder.FontAtlas.BuildTask;
                if (buildTask != null)
                    await Task.WhenAny(buildTask, Task.Delay(5000));
                else
                    await Task.Delay(1500);

                LogStartupSummary();
            }
            catch (Exception ex)
            {
                log.Debug($"[PlateFontManager] 启动汇总日志等待异常: {ex.Message}");
            }
        });
    }

    private void LogStartupSummary()
    {
        lock (syncLock)
        {
            if (disposed)
                return;

            var sb = new StringBuilder("[PlateFontManager] 字体加载汇总: ");
            bool first = true;
            foreach (var opt in options)
            {
                if (!first) sb.Append(" | ");
                first = false;

                if (!handles.TryGetValue(opt.Id, out var entry))
                {
                    sb.Append(opt.Id).Append("=Missing");
                    continue;
                }

                var ex = entry.Handle.LoadException;
                if (ex != null)
                {
                    sb.Append(opt.Id).Append("=ERR(").Append(ex.Message).Append(')');
                }
                else
                {
                    sb.Append(opt.Id).Append('=').Append(entry.Handle.Available ? "OK" : "Pending");
                }
            }

            log.Information(sb.ToString());
        }
    }

    private void LogGetFontDiagnosticOnce(string fontId, bool found, IFontHandle? handle)
    {
        string stateKey;
        if (!found || handle == null)
        {
            stateKey = "not_found";
        }
        else if (handle.LoadException != null)
        {
            stateKey = $"err:{handle.LoadException.Message}";
        }
        else if (!handle.Available)
        {
            stateKey = "not_available";
        }
        else
        {
            bool lockOk = false;
            bool isNull = true;
            bool isLoaded = false;
            try
            {
                using var locked = handle.TryLock(out _);
                if (locked != null)
                {
                    lockOk = true;
                    isNull = locked.ImFont.IsNull;
                    isLoaded = !isNull && locked.ImFont.IsLoaded();
                }
            }
            catch (Exception ex)
            {
                stateKey = $"lock_err:{ex.Message}";
                if (!loggedHandleStates.TryGetValue(fontId, out var prevErr) || prevErr != stateKey)
                {
                    loggedHandleStates[fontId] = stateKey;
                    log.Warning($"[PlateFontManager] GetFontHandle('{fontId}'): found=true, Available=true, TryLock 异常: {ex.Message}");
                }
                return;
            }

            stateKey = $"ok:{lockOk}:{isNull}:{isLoaded}";
            if (!loggedHandleStates.TryGetValue(fontId, out var prevOk) || prevOk != stateKey)
            {
                loggedHandleStates[fontId] = stateKey;
                log.Information(
                    $"[PlateFontManager] GetFontHandle('{fontId}'): found=true, Available=true, LoadException=null, TryLock={lockOk}, ImFont.IsNull={isNull}, IsLoaded={isLoaded}");
            }
            return;
        }

        if (!loggedHandleStates.TryGetValue(fontId, out var prev) || prev != stateKey)
        {
            loggedHandleStates[fontId] = stateKey;
            if (handle?.LoadException != null)
            {
                log.Warning(
                    $"[PlateFontManager] GetFontHandle('{fontId}'): found={found}, Available={handle.Available}, LoadException={handle.LoadException.Message}");
            }
            else
            {
                log.Information(
                    $"[PlateFontManager] GetFontHandle('{fontId}'): found={found}, Available={handle?.Available ?? false}, LoadException=null");
            }
        }
    }

    private static unsafe bool CanRenderSample(ImFontPtr font, string sample)
    {
        if (font.IsNull || !font.IsLoaded())
            return false;

        try
        {
            foreach (var rune in sample.EnumerateRunes())
            {
                if (!rune.IsBmp)
                    return false;
                if (font.FindGlyphNoFallback((ushort)rune.Value) == null)
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (syncLock)
        {
            if (disposed)
                return;
            disposed = true;

            foreach (var entry in handles.Values)
            {
                try
                {
                    entry.Handle.Dispose();
                }
                catch
                {
                    // 忽略释放阶段异常
                }
            }

            handles.Clear();
            options.Clear();
            loggedHandleStates.Clear();
        }
    }
}
