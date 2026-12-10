using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace NameplateSync.Services;

public class StickerManager : IDisposable
{
    private readonly ITextureProvider textureProvider;
    private readonly IPluginLog log;
    private readonly string stickerDir;

    private readonly Dictionary<string, ISharedImmediateTexture> builtinTextures = new();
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
        this.stickerDir = Path.Combine(assemblyDir, "Assets", "Stickers");
        LoadBuiltinStickers();
    }

    private void LoadBuiltinStickers()
    {
        foreach (var (id, _) in BuiltinStickers)
        {
            if (id == "custom") continue;
            var path = Path.Combine(stickerDir, $"{id}.png");
            if (File.Exists(path))
            {
                builtinTextures[id] = textureProvider.GetFromFile(path);
            }
            else
            {
                log.Warning($"内置贴纸缺失: {path}");
            }
        }
    }

    public IDalamudTextureWrap? GetStickerTexture(string stickerId, string? customBase64)
    {
        if (stickerId != "custom")
        {
            if (builtinTextures.TryGetValue(stickerId, out var shared))
                return shared.GetWrapOrDefault();
            return null;
        }

        if (string.IsNullOrWhiteSpace(customBase64))
            return null;

        var hash = ComputeShortHash(customBase64);
        if (customTextures.TryGetValue(hash, out var wrap))
            return wrap;

        if (loadingKeys.TryAdd(hash, true))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var bytes = Convert.FromBase64String(customBase64);
                    // 限制最大 64KB 防止恶意大图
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
        foreach (var kv in customTextures)
        {
            kv.Value?.Dispose();
        }
        customTextures.Clear();
    }
}
