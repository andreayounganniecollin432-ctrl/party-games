using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace NameplateSync.Services;

/// <summary>
/// 自定义铭牌字体管理器：
/// 1) 从程序集内嵌资源直接通过内存字节数组加载 7 款开源 TTF 字体；
/// 2) 保留系统斜体 C:\Windows\Fonts\ariali.ttf 作为兜底；
/// 3) 扫描插件配置目录 fonts\*.ttf 支持用户自定义字体（启动时扫描 + 打开配置窗口/手动刷新时增量扫描）。
/// </summary>
public sealed class PlateFontManager : IDisposable
{
    public const string DefaultFontId = "builtin-oswald-italic";
    public const string SystemArialItalicId = "system-arial-italic";
    private const string SystemArialItalicPath = @"C:\Windows\Fonts\ariali.ttf";
    private const float AtlasFontSizePx = 26f;

    public sealed record PlateFontOption(
        string Id,
        string Label,
        bool IsInherentlyItalic,
        bool IsUserFont);

    private sealed record BuiltinFontSpec(
        string Id,
        string Label,
        string ResourceName,
        bool IsInherentlyItalic);

    private static readonly BuiltinFontSpec[] BuiltinFonts =
    [
        new("builtin-oswald-italic", "艺术斜体 (Oswald)", "plate-oswald-italic.ttf", true),
        new("builtin-orbitron", "科幻霓虹 (Orbitron)", "plate-orbitron.ttf", false),
        new("builtin-rajdhani", "紧凑窄体 (Rajdhani)", "plate-rajdhani.ttf", false),
        new("builtin-baloo2", "软萌粗圆 (Baloo 2)", "plate-baloo2.ttf", false),
        new("builtin-fredoka", "奶糖圆体 (Fredoka)", "plate-fredoka.ttf", false),
        new("builtin-quicksand", "轻盈圆润 (Quicksand)", "plate-quicksand.ttf", false),
        new("builtin-comicneue", "可爱手写 (Comic Neue)", "plate-comicneue.ttf", false),
        // 唯一含中文字形的内置字体：已子集化到 GB2312 一级字库 3755 字，1.03MB
        // （原字体 3.27MB）。中文名想圆润只能靠它。
        new("builtin-mplus-rounded", "中文圆体 (M PLUS Rounded)", "plate-mplus-rounded.ttf", false),
    ];

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IPluginLog log;
    private readonly object syncLock = new();
    private readonly List<PlateFontOption> options = [];
    private readonly Dictionary<string, (IFontHandle Handle, PlateFontOption Option)> handles =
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

        LoadBuiltinFonts();
        LoadSystemFallbackFont();
        RefreshUserFonts();
    }

    /// <summary>
    /// 按 fontId 获取对应字体句柄；若未找到或加载失败，按 内置默认 → 系统斜体 → null 逐级回退。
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

            if (!string.IsNullOrWhiteSpace(fontId)
                && handles.TryGetValue(fontId.Trim(), out var chosen)
                && chosen.Handle is { Available: true, LoadException: null })
            {
                isInherentlyItalic = chosen.Option.IsInherentlyItalic;
                return chosen.Handle;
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
    /// 增量扫描用户字体目录（pluginConfigs\NameplateSync\fonts\*.ttf），仅追加新发现的字体，
    /// 不销毁已在使用的句柄，确保绘制线程安全。
    /// </summary>
    public void RefreshUserFonts()
    {
        lock (syncLock)
        {
            if (disposed)
                return;

            try
            {
                if (!Directory.Exists(UserFontsDirectory))
                    return;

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

                    var handle = TryCreateFileFontHandle(fullPath, fileName);
                    if (handle == null)
                        continue;

                    string label = $"自定义: {Path.GetFileNameWithoutExtension(fileName)}";
                    var option = new PlateFontOption(id, label, false, true);
                    handles[id] = (handle, option);
                    options.Add(option);
                }
            }
            catch (Exception ex)
            {
                log.Warning($"扫描用户自定义字体目录 {UserFontsDirectory} 失败: {ex.Message}");
            }
        }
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
                    log.Warning($"未找到内嵌铭牌字体资源 {spec.ResourceName}，已跳过。");
                    continue;
                }

                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var fontBytes = ms.ToArray();
                if (fontBytes.Length < 64)
                {
                    log.Warning($"内嵌铭牌字体资源 {spec.ResourceName} 内容异常（{fontBytes.Length} bytes），已跳过。");
                    continue;
                }

                var handle = pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
                {
                    var fontCfg = new SafeFontConfig { SizePx = AtlasFontSizePx };
                    var font = tk.AddFontFromMemory(fontBytes.AsSpan(), in fontCfg, spec.ResourceName);
                    try
                    {
                        var mergeCfg = new SafeFontConfig { SizePx = AtlasFontSizePx, MergeFont = font };
                        tk.AttachExtraGlyphsForDalamudLanguage(in mergeCfg);
                    }
                    catch (Exception ex)
                    {
                        log.Debug($"内嵌铭牌字体 {spec.ResourceName} 合并附加语言字形失败: {ex.Message}");
                    }
                    tk.Font = font;
                }));

                var option = new PlateFontOption(spec.Id, spec.Label, spec.IsInherentlyItalic, false);
                handles[spec.Id] = (handle, option);
                options.Add(option);
            }
            catch (Exception ex)
            {
                log.Warning($"加载内嵌铭牌字体 {spec.ResourceName} 失败: {ex.Message}");
            }
        }
    }

    private void LoadSystemFallbackFont()
    {
        if (!File.Exists(SystemArialItalicPath))
        {
            log.Information($"未找到系统斜体字体 {SystemArialItalicPath}，跳过注册。");
            return;
        }

        var handle = TryCreateFileFontHandle(SystemArialItalicPath, "ariali.ttf");
        if (handle == null)
            return;

        var option = new PlateFontOption(SystemArialItalicId, "系统斜体 (Arial Italic)", true, false);
        handles[SystemArialItalicId] = (handle, option);
        options.Add(option);
    }

    private IFontHandle? TryCreateFileFontHandle(string fullPath, string debugTag)
    {
        try
        {
            return pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
            {
                var fontCfg = new SafeFontConfig { SizePx = AtlasFontSizePx };
                var font = tk.AddFontFromFile(fullPath, in fontCfg);
                try
                {
                    var mergeCfg = new SafeFontConfig { SizePx = AtlasFontSizePx, MergeFont = font };
                    tk.AttachExtraGlyphsForDalamudLanguage(in mergeCfg);
                }
                catch (Exception ex)
                {
                    log.Debug($"铭牌字体 {debugTag} 合并附加语言字形失败: {ex.Message}");
                }
                tk.Font = font;
            }));
        }
        catch (Exception ex)
        {
            log.Warning($"注册铭牌字体 {debugTag} ({fullPath}) 失败: {ex.Message}");
            return null;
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
        }
    }
}
