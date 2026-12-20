using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using NameplateSync.Effects;
using NameplateSync.Models;

namespace NameplateSync.Services;

public class SyncClient : IDisposable
{
    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly Func<string?>? getCurrentLocalPlayerKey;
    private readonly ConcurrentDictionary<string, NameplateProfile?> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> pendingQueryTime = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> pendingDeletes = new(StringComparer.OrdinalIgnoreCase);

    private ClientWebSocket? ws;
    private CancellationTokenSource? cts;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private long lastStatsRequestTs;

    public bool IsConnected => ws is { State: WebSocketState.Open };
    public string StatusText { get; private set; } = "未连接";
    public int OnlineCount { get; private set; }
    public int ProfileCount { get; private set; }

    public SyncClient(Configuration config, IPluginLog log, Func<string?>? getCurrentLocalPlayerKey = null)
    {
        this.config = config;
        this.log = log;
        this.getCurrentLocalPlayerKey = getCurrentLocalPlayerKey;
    }

    public void Start()
    {
        if (!config.EnableSync)
        {
            StatusText = "已关闭同步";
            return;
        }

        Stop();
        cts = new CancellationTokenSource();
        _ = Task.Run(() => ConnectionLoopAsync(cts.Token));
    }

    public void Stop()
    {
        try
        {
            cts?.Cancel();
            ws?.Abort();
            ws?.Dispose();
        }
        catch { /* ignore */ }
        ws = null;
        OnlineCount = 0;
        ProfileCount = 0;
        FailAllPendingDeletes();
        StatusText = "已断开";
    }

    public NameplateProfile? GetOrRequestProfile(string playerKey)
    {
        var normalizedKey = playerKey?.Trim();
        if (string.IsNullOrEmpty(normalizedKey))
            return null;

        if (cache.TryGetValue(normalizedKey, out var profile))
            return profile;

        if (!IsConnected)
            return null;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pendingQueryTime.TryGetValue(normalizedKey, out var lastTs) && now - lastTs < 15)
            return null;

        pendingQueryTime[normalizedKey] = now;
        _ = SendJsonAsync(new { type = "query", keys = new[] { normalizedKey } });
        return null;
    }

    public void ClearCache()
    {
        cache.Clear();
        pendingQueryTime.Clear();
    }

    /// <summary>
    /// 请求服务端删除指定 playerKey 的云端配置记录，并等待 deleted 响应（默认超时 8 秒）。
    /// 收到 deleted 后仅清理本地远端缓存，不清空本地 MyProfile；失败或超时返回 false 且不抛异常。
    /// </summary>
    public async Task<bool> DeleteProfileAsync(string playerKey, int timeoutMs = 8000)
    {
        try
        {
            var normalizedKey = playerKey?.Trim();
            if (string.IsNullOrEmpty(normalizedKey) || normalizedKey.Length > 128)
            {
                log.Warning("删除云端配置失败：playerKey 为空或超过 128 字符。");
                return false;
            }

            if (!IsConnected)
            {
                log.Warning($"删除云端配置失败（{normalizedKey}）：当前未连接到同步服务器。");
                return false;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingDeletes.AddOrUpdate(normalizedKey, tcs, (_, prev) =>
            {
                prev.TrySetResult(false);
                return tcs;
            });

            try
            {
                await SendJsonAsync(new { type = "delete", playerKey = normalizedKey });
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(Math.Max(1000, timeoutMs)));
                if (completed == tcs.Task && await tcs.Task)
                {
                    log.Information($"已删除云端配置记录: {normalizedKey}");
                    return true;
                }

                log.Warning($"删除云端配置超时或被拒绝（{normalizedKey}）：服务端可能尚未部署 delete 协议或连接中断。");
                return false;
            }
            finally
            {
                pendingDeletes.TryRemove(normalizedKey, out _);
            }
        }
        catch (Exception ex)
        {
            log.Warning($"删除云端配置异常（{playerKey}）: {ex.Message}");
            return false;
        }
    }

    private void FailAllPendingDeletes()
    {
        foreach (var kv in pendingDeletes)
        {
            if (pendingDeletes.TryRemove(kv.Key, out var tcs))
                tcs.TrySetResult(false);
        }
    }

    public Task PublishProfileAsync(NameplateProfile profile)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(profile.PlayerKey))
            return Task.CompletedTask;

        // 防止登录他人账号时把本地 MyProfile 上传到他人 key 造成云端污染
        if (getCurrentLocalPlayerKey != null)
        {
            var currentKey = getCurrentLocalPlayerKey();
            if (!NameplateService.IsProfileOwner(profile, currentKey))
            {
                log.Information($"跳过云端上传：配置所属角色 ({profile.PlayerKey}) 与当前登录角色 ({currentKey ?? "未登录"}) 不一致。");
                return Task.CompletedTask;
            }
        }

        profile.PlayerKey = profile.PlayerKey.Trim();
        profile.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return SendJsonAsync(new { type = "upsert", profile });
    }

    private async Task ConnectionLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && config.EnableSync)
        {
            try
            {
                StatusText = "正在连接...";
                ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(config.ServerUrl), token);
                StatusText = "已连接";
                log.Information($"NameplateSync 已连接到同步服务器: {config.ServerUrl}");

                if (!string.IsNullOrWhiteSpace(config.MyProfile.PlayerKey)
                    && (getCurrentLocalPlayerKey == null
                        || NameplateService.IsProfileOwner(config.MyProfile, getCurrentLocalPlayerKey())))
                {
                    await PublishProfileAsync(config.MyProfile);
                }

                // 兼容未主动推送 stats 的旧服务器：连接后节流请求一次（30 秒内不重复发，避免重连风暴放大请求）
                var nowTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (nowTs - lastStatsRequestTs >= 30)
                {
                    lastStatsRequestTs = nowTs;
                    await SendJsonAsync(new { type = "stats" });
                }

                await ReceiveLoopAsync(ws, token);
                OnlineCount = 0;
                ProfileCount = 0;
                FailAllPendingDeletes();
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                OnlineCount = 0;
                ProfileCount = 0;
                FailAllPendingDeletes();
                StatusText = $"重连中 ({ex.Message})";
                log.Warning($"NameplateSync 连接断开: {ex.Message}");
            }

            try
            {
                await Task.Delay(5000, token);
            }
            catch { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16384];
        var sb = new StringBuilder();

        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close)
                break;

            sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (!result.EndOfMessage)
                continue;

            HandleMessage(sb.ToString());
            sb.Clear();
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 无论消息是什么 type，只要携带了 online / profiles 字段就更新（旧服务器无此字段时静默保持 0）
            if (root.TryGetProperty("online", out var onlineProp)
                && onlineProp.ValueKind == JsonValueKind.Number
                && onlineProp.TryGetInt32(out var onlineVal)
                && onlineVal >= 0)
            {
                OnlineCount = onlineVal;
            }

            if (root.TryGetProperty("profiles", out var profilesProp)
                && profilesProp.ValueKind == JsonValueKind.Number
                && profilesProp.TryGetInt32(out var profilesVal)
                && profilesVal >= 0)
            {
                ProfileCount = profilesVal;
            }

            if (!root.TryGetProperty("type", out var typeProp))
                return;

            var type = typeProp.GetString();
            if (type == "stats")
            {
                return;
            }

            if (type == "deleted")
            {
                string? deletedKey = null;
                if (root.TryGetProperty("playerKey", out var pkProp))
                    deletedKey = pkProp.GetString()?.Trim();
                else if (root.TryGetProperty("PlayerKey", out var pkProp2))
                    deletedKey = pkProp2.GetString()?.Trim();

                if (!string.IsNullOrEmpty(deletedKey))
                {
                    cache.TryRemove(deletedKey, out _);
                    pendingQueryTime.TryRemove(deletedKey, out _);
                    if (pendingDeletes.TryRemove(deletedKey, out var tcs))
                        tcs.TrySetResult(true);
                }
                return;
            }

            if (type == "error")
            {
                var errMsg = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : "unknown error";
                log.Warning($"同步服务器返回错误: {errMsg}");
                return;
            }

            if (type == "profiles" && root.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    var profile = SanitizeRemote(item.Deserialize<NameplateProfile>(RemoteJsonOpts));
                    if (profile != null && !string.IsNullOrWhiteSpace(profile.PlayerKey))
                    {
                        profile.PlayerKey = profile.PlayerKey.Trim();
                        if (profile.EffectId < 0)
                            profile.Migrate();
                        cache[profile.PlayerKey] = profile;
                    }
                }
            }
            else if (type == "profile_update" && root.TryGetProperty("profile", out var pElem))
            {
                var profile = SanitizeRemote(pElem.Deserialize<NameplateProfile>(RemoteJsonOpts));
                if (profile != null && !string.IsNullOrWhiteSpace(profile.PlayerKey))
                {
                    profile.PlayerKey = profile.PlayerKey.Trim();
                    if (profile.EffectId < 0)
                        profile.Migrate();
                    cache[profile.PlayerKey] = profile;
                }
            }
        }
        catch (Exception ex)
        {
            log.Warning($"解析同步消息失败: {ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions RemoteJsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// 远端 Profile 来自公共 WebSocket，任何人都能发，内容不可信。
    /// 这里做长度 / 格式 / 范围清洗，避免异常数据进入渲染路径
    /// （比如超长 CustomName 塞进游戏名牌缓冲区）。
    /// </summary>
    private static NameplateProfile? SanitizeRemote(NameplateProfile? p)
    {
        if (p == null)
            return null;

        // 名称：限制长度（本地输入框是 48，远端不设防）
        if (!string.IsNullOrEmpty(p.CustomName) && p.CustomName.Length > 48)
            p.CustomName = p.CustomName[..48];

        // Hex 颜色：格式不对就回退默认
        static string Hex(string? v, string fallback)
            => !string.IsNullOrWhiteSpace(v) && v.Length == 7 && v[0] == '#'
               && v.Skip(1).All(Uri.IsHexDigit) ? v : fallback;

        p.StartColorHex = Hex(p.StartColorHex, "#FF9EBB");
        p.EndColorHex = Hex(p.EndColorHex, "#9ED8FF");
        p.GlowColorHex = Hex(p.GlowColorHex, "#3A1C2E");
        p.FillColorHex = Hex(p.FillColorHex, "#FFFFFF");
        p.EdgeColorHex = Hex(p.EdgeColorHex, "#3A1C2E");
        p.PlateGlowHex = Hex(p.PlateGlowHex, "#FF6AF0");
        p.PlateStartHex = Hex(p.PlateStartHex, "#D63BFF");
        p.PlateEndHex = Hex(p.PlateEndHex, "#7B2CBF");
        p.PlateFillHex = Hex(p.PlateFillHex, "#FFFFFF");
        p.PlateOutlineHex = Hex(p.PlateOutlineHex, "#FFB6D5");
        p.PlateInnerOutlineHex = Hex(p.PlateInnerOutlineHex, "#FF7FA8");
        p.PlatePawHex = Hex(p.PlatePawHex, "#FF8FB8");

        if (p.CustomPaletteHexes != null)
        {
            if (p.CustomPaletteHexes.Length > 16)
                p.CustomPaletteHexes = p.CustomPaletteHexes[..16];
            for (int i = 0; i < p.CustomPaletteHexes.Length; i++)
                p.CustomPaletteHexes[i] = Hex(p.CustomPaletteHexes[i], "#FFFFFF");
        }

        // 数值：全部夹到 UI 允许的区间
        static float Clamp(float v, float lo, float hi, float fallback)
            => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;

        p.FlowSpeed = Clamp(p.FlowSpeed, 0.1f, 5f, 1f);
        p.SparkleCount = Math.Clamp(p.SparkleCount, 0, 64);
        p.StickerSize = Clamp(p.StickerSize, 0f, 128f, 24f);
        p.ParticleScale = Clamp(p.ParticleScale, 0.1f, 5f, 1f);
        p.EdgeStrength = Clamp(p.EdgeStrength, 0f, 2f, 0.6f);
        p.EdgeIntensity = Clamp(p.EdgeIntensity, 0.2f, 1.5f, 0.45f);
        p.PlateOpacity = Clamp(p.PlateOpacity, 0.2f, 1f, 1f);
        p.PlateScale = Clamp(p.PlateScale, 0.6f, 1.6f, 1f);
        p.PlateOffsetX = Clamp(p.PlateOffsetX, -200f, 200f, 0f);
        p.PlateOffsetY = Clamp(p.PlateOffsetY, -200f, 200f, 0f);
        p.PlateFontScale = Clamp(p.PlateFontScale, 0.7f, 1.6f, 1f);
        p.PlateLetterSpacing = Clamp(p.PlateLetterSpacing, -2f, 8f, 0f);
        p.PlateTextOutlineWidth = Math.Clamp(p.PlateTextOutlineWidth, 1, 3);
        p.PlateCornerRadius = Clamp(p.PlateCornerRadius, 0f, 1f, 1f);
        p.PlateOutlineWidth = Clamp(p.PlateOutlineWidth, 1f, 6f, 2f);
        p.PlateOutlineGap = Clamp(p.PlateOutlineGap, 0f, 6f, 2f);
        p.PlateInnerOutlineWidth = Clamp(p.PlateInnerOutlineWidth, 0f,4f, 1f);
        p.PlatePawScale = Clamp(p.PlatePawScale, 0.5f, 2f, 1f);

        // 字体 id：只接受已知前缀，避免任意字符串进入字体解析路径
        if (string.IsNullOrWhiteSpace(p.PlateFontId)
            || p.PlateFontId.Length > 64
            || !(p.PlateFontId.StartsWith("builtin-", StringComparison.Ordinal)
                 || p.PlateFontId == "system-arial-italic"
                 || p.PlateFontId.StartsWith("user:", StringComparison.Ordinal)))
        {
            p.PlateFontId = "system-arial-italic";
        }

        // 特效 / 粒子 / 样式枚举：非法值回退 0
        if (p.EffectId < -1 || p.EffectId > 9) p.EffectId = -1;
        if (p.FlowMode < 0 || p.FlowMode > 5) p.FlowMode = 0;
        p.ParticleKindId = Math.Clamp(p.ParticleKindId, 0, 9);
        p.FillMode = p.FillMode == 1 ? 1 : 0;
        p.EdgeMode = p.EdgeMode is 1 or 2 ? p.EdgeMode : 0;
        p.PlateStyle = Math.Clamp(p.PlateStyle, 0, 2);
        if (p.PlateThemeId != "cat-white" && p.PlateThemeId != "purple")
            p.PlateThemeId = "cat-white";
        p.PlateVectorStyleId = CustomPlateRenderer.NormalizeVectorStyleId(p.PlateVectorStyleId);

        // 自定义贴纸 base64：避免把超大图片塞进纹理
        if (p.CustomStickerBase64 != null && p.CustomStickerBase64.Length > 200_000)
            p.CustomStickerBase64 = null;

        return p;
    }

    private async Task SendJsonAsync(object payload)
    {
        if (ws is not { State: WebSocketState.Open })
            return;

        await sendLock.WaitAsync();
        try
        {
            var json = JsonSerializer.Serialize(payload);
            var bytes = Encoding.UTF8.GetBytes(json);
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.Warning($"发送同步消息失败: {ex.Message}");
        }
        finally
        {
            sendLock.Release();
        }
    }

    public void Dispose()
    {
        Stop();
        sendLock.Dispose();
    }
}
