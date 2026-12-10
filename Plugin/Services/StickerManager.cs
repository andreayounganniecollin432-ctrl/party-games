using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace NameplateSync.Services;

public class StickerManager : IDisposable
{
    private readonly ITextureProvider textureProvider;
    private readonly IPluginLog log;

    private readonly ConcurrentDictionary<string, IDalamudTextureWrap?> builtinTextures = new();
    private readonly ConcurrentDictionary<string, IDalamudTextureWrap?> customTextures = new();
    private readonly ConcurrentDictionary<string, bool> loadingKeys = new();

    public static readonly (string Id, string Label)[] BuiltinStickers =
    [
        ("cat_paw", "猫肉垫"),
        ("heart", "小爱心"),
        ("star", "小星星"),
        ("crown", "小皇冠"),
        ("custom", "自定义 PNG"),
    ];

    public StickerManager(ITextureProvider textureProvider, IPluginLog log, string assemblyDir)
    {
        this.textureProvider = textureProvider;
        this.log = log;
        LoadBuiltinStickers();
    }

    private void LoadBuiltinStickers()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resNames = asm.GetManifestResourceNames();

        foreach (var (id, _) in BuiltinStickers)
        {
            if (id == "custom") continue;

            var targetSuffix = $".{id}.png";
            var resName = resNames.FirstOrDefault(n => n.EndsWith(targetSuffix, StringComparison.OrdinalIgnoreCase));
            if (resName == null)
            {
                log.Warning($"未找到内置嵌入贴纸资源: {id}");
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    using var stream = asm.GetManifestResourceStream(resName);
                    if (stream == null) return;
                    using var ms = new MemoryStream();
                    await stream.CopyToAsync(ms);
                    var wrap = await textureProvider.CreateFromImageAsync(ms.ToArray());
                    builtinTextures[id] = wrap;
                }
                catch (Exception ex)
                {
                    log.Warning($"加载内置贴纸 {id} 失败: {ex.Message}");
                }
            });
        }
    }

    public IDalamudTextureWrap? GetStickerTexture(string stickerId, string? customBase64)
    {
        if (stickerId != "custom")
        {
            return builtinTextures.TryGetValue(stickerId, out var wrap) ? wrap : null;
        }

        if (string.IsNullOrWhiteSpace(customBase64))
            return null;

        var hash = ComputeShortHash(customBase64);
        if (customTextures.TryGetValue(hash, out var customWrap))
            return customWrap;

        if (loadingKeys.TryAdd(hash, true))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var bytes = Convert.FromBase64String(customBase64);
                    if (bytes.Length > 65536) return;
                    var created = await textureProvider.CreateFromImageAsync(bytes);
                    customTextures[hash] = created;
                }
                catch (Exception ex)
                {
                    log.Warning($"解码自定义贴纸失败: {ex.Message}");
                }
                finally
                {
                    loadingKeys.TryRemove(hash, out _);
                }
            });
        }

        return null;
    }

    private static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }

    public void Dispose()
    {
        foreach (var kv in builtinTextures) kv.Value?.Dispose();
        builtinTextures.Clear();
        foreach (var kv in customTextures) kv.Value?.Dispose();
        customTextures.Clear();
    }
}
