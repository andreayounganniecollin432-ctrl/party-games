using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

const string DataFile = "profiles.json";
var profiles = new ConcurrentDictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
var clients = new ConcurrentDictionary<Guid, WebSocket>();

// 启动时加载已保存的个性化数据
if (File.Exists(DataFile))
{
    try
    {
        var saved = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(DataFile));
        if (saved != null)
        {
            foreach (var kv in saved) profiles[kv.Key] = kv.Value;
        }
        Console.WriteLine($"已加载 {profiles.Count} 条玩家个性化配置。");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"加载 {DataFile} 失败: {ex.Message}");
    }
}

void SaveToDisk()
{
    try
    {
        var json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(DataFile, json);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"保存 {DataFile} 失败: {ex.Message}");
    }
}

static async Task SendJsonAsync(WebSocket ws, object payload)
{
    if (ws.State != WebSocketState.Open) return;
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
}

app.MapGet("/", () => $"NameplateSync Server Running. Online: {clients.Count}, Profiles: {profiles.Count}");

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    var clientId = Guid.NewGuid();
    clients[clientId] = ws;
    Console.WriteLine($"[+{clientId.ToString()[..6]}] 客户端已连接，当前在线: {clients.Count}");

    var buffer = new byte[16384];
    var sb = new StringBuilder();

    try
    {
        while (ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close) break;

            sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (!result.EndOfMessage) continue;

            var msg = sb.ToString();
            sb.Clear();

            try
            {
                using var doc = JsonDocument.Parse(msg);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

                if (type == "upsert" && root.TryGetProperty("profile", out var profileElem))
                {
                    if (profileElem.TryGetProperty("PlayerKey", out var keyProp) ||
                        profileElem.TryGetProperty("playerKey", out keyProp))
                    {
                        var key = keyProp.GetString();
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            var cloned = profileElem.Clone();
                            profiles[key] = cloned;
                            SaveToDisk();

                            // 广播给所有在线客户端
                            var updatePayload = new { type = "profile_update", profile = cloned };
                            foreach (var peer in clients.Values)
                            {
                                _ = SendJsonAsync(peer, updatePayload);
                            }
                        }
                    }
                }
                else if (type == "query" && root.TryGetProperty("keys", out var keysElem))
                {
                    var found = new List<JsonElement>();
                    foreach (var k in keysElem.EnumerateArray())
                    {
                        var key = k.GetString();
                        if (!string.IsNullOrWhiteSpace(key) && profiles.TryGetValue(key, out var prof))
                        {
                            found.Add(prof);
                        }
                    }
                    await SendJsonAsync(ws, new { type = "profiles", items = found });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"处理消息异常: {ex.Message}");
            }
        }
    }
    finally
    {
        clients.TryRemove(clientId, out _);
        Console.WriteLine($"[-{clientId.ToString()[..6]}] 客户端断开，当前在线: {clients.Count}");
    }
});

app.Run("http://0.0.0.0:5088");
