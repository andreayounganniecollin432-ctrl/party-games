using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using NameplateSync.Models;

namespace NameplateSync.Services;

public class SyncClient : IDisposable
{
    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly ConcurrentDictionary<string, NameplateProfile?> cache = new();
    private readonly ConcurrentDictionary<string, long> pendingQueryTime = new();

    private ClientWebSocket? ws;
    private CancellationTokenSource? cts;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private long lastStatsRequestTs;

    public bool IsConnected => ws is { State: WebSocketState.Open };
    public string StatusText { get; private set; } = "未连接";
    public int OnlineCount { get; private set; }
    public int ProfileCount { get; private set; }

    public SyncClient(Configuration config, IPluginLog log)
    {
        this.config = config;
        this.log = log;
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
        StatusText = "已断开";
    }

    public NameplateProfile? GetOrRequestProfile(string playerKey)
    {
        if (cache.TryGetValue(playerKey, out var profile))
            return profile;

        if (!IsConnected)
            return null;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pendingQueryTime.TryGetValue(playerKey, out var lastTs) && now - lastTs < 15)
            return null;

        pendingQueryTime[playerKey] = now;
        _ = SendJsonAsync(new { type = "query", keys = new[] { playerKey } });
        return null;
    }

    public Task PublishProfileAsync(NameplateProfile profile)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(profile.PlayerKey))
            return Task.CompletedTask;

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

                if (!string.IsNullOrWhiteSpace(config.MyProfile.PlayerKey))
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
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                OnlineCount = 0;
                ProfileCount = 0;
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

            if (type == "profiles" && root.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    var profile = item.Deserialize<NameplateProfile>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (profile != null && !string.IsNullOrWhiteSpace(profile.PlayerKey))
                    {
                        if (profile.EffectId < 0)
                            profile.Migrate();
                        cache[profile.PlayerKey] = profile;
                    }
                }
            }
            else if (type == "profile_update" && root.TryGetProperty("profile", out var pElem))
            {
                var profile = pElem.Deserialize<NameplateProfile>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (profile != null && !string.IsNullOrWhiteSpace(profile.PlayerKey))
                {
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
