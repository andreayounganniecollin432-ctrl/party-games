# NameplateSync - FFXIV 国服玩家 ID 个性化与贴纸同步插件

支持自定义显示名称、纯色/渐变色/描边色、ID 旁贴纸元素（内置猫肉垫、爱心、星星、皇冠，支持导入自定义 64KB 以内 PNG），并通过独立 WebSocket 服务端实时同步给所有安装本插件的玩家。

## 目录结构
- `Plugin/`：Dalamud 客户端插件（C# / .NET 8 / API Level 11）
- `Server/`：轻量级 ASP.NET Core WebSocket 同步服务端（零数据库依赖，自动持久化到 `profiles.json`）

---

## 1. 部署同步服务端（在你的服务器上）

服务器需安装 [.NET 8 SDK 或 ASP.NET Core Runtime 8](https://dotnet.microsoft.com/download/dotnet/8.0)。

```bash
cd Server
dotnet run -c Release
```
默认监听 `http://0.0.0.0:5088`，WebSocket 端点为 `/ws`。

如使用 Nginx 反向代理并开启 HTTPS（推荐，客户端填 `wss://你的域名/ws`）：
```nginx
location /ws {
    proxy_pass http://127.0.0.1:5088/ws;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "Upgrade";
    proxy_set_header Host $host;
}
```

---

## 2. 编译并在国服卫月加载插件

1. 在本机安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。
2. 确认国服卫月当前的 API Level（如为 API 11 可直接编译；若已升级至 API 12，请同步修改 `Plugin/NameplateSync.csproj` 中的 `Dalamud.NET.Sdk` 版本和 `Plugin/NameplateSync.json` 中的 `DalamudApiLevel`）。
3. 编译插件：
   ```bash
   cd Plugin
   dotnet build -c Release
   ```
4. 在游戏内打开卫月设置 → **试验性 / 开发插件路径（Dev Plugin Locations）**，添加：
   `c:\Coral Gemini\NameplateSync\Plugin\bin\Release\NameplateSync\NameplateSync.dll`
5. 游戏内输入 `/npsync` 打开设置窗口，填入你的服务器地址（`ws://你的IP:5088/ws` 或 `wss://你的域名/ws`），点击保存并同步即可！
