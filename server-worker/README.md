# NameplateSync 同步服务器（Cloudflare Workers 版）

现有 `Server/`（ASP.NET Core）的 Serverless 替代版。**协议完全兼容**，插件只需要改一个 URL。

## 为什么要 Durable Object

原来的服务器是个常驻进程，能持有「所有在线连接的列表」，`upsert` 之后向所有人广播。
Worker 是无状态的，每个请求独立，拿不到这个列表 —— 广播就必须交给**单实例**的 Durable Object。

所以结构是：

```
客户端 ──wss──► Worker（index.js）──► Durable Object: SyncRoom（room.js）
                                        ├─ 持有全部 WebSocket
                                        ├─ ctx.storage 存 profile
                                        └─ upsert 后广播 profile_update
```

用 **Hibernation API**（`ctx.acceptWebSocket`）而不是 `accept()`：房间没人说话时 DO 会休眠，
不持续消耗 duration —— 免费额度才扛得住。

## 协议（和现有插件一致）

| 方向 | 消息 |
|---|---|
| C → S | `{"type":"upsert","profile":{...}}` |
| C → S | `{"type":"query","keys":["名字@服务器"]}` |
| S → C | `{"type":"profile_update","profile":{...}}`（广播给所有人） |
| S → C | `{"type":"profiles","items":[...]}`（只回发送者） |

## 部署

需要 Cloudflare 账号（免费档即可）。

```bash
cd server-worker

# 1. 登录（浏览器里点一下）
npx wrangler@latest login

# 2. 首次部署
npx wrangler@latest deploy
```

部署成功后会打印一个地址：

```
https://nameplatesync.<你的子域>.workers.dev
```

## 插件里要改的地方

`Plugin/Configuration.cs` 的默认值：

```csharp
// 旧（明文 ws://，不安全）
public string ServerUrl { get; set; } = "ws://111.230.152.180:5088/ws";

// 新（Workers 自带 TLS）
public string ServerUrl { get; set; } = "wss://nameplatesync.<你的子域>.workers.dev/ws";
```

已经装了插件的玩家改不了代码里的默认值，可以在 `/npsync` 的「WebSocket 服务器地址」里手动填，
或者你直接改默认值重发一个版本。

## 导入旧数据（可选）

旧服务器上的 `profiles.json` 想直接搬过来：

```bash
# 先设一个导入口令（只存在 Worker 的 secret 里）
npx wrangler@latest secret put IMPORT_TOKEN

# 然后把旧 profiles.json 推上去
curl -X POST "https://nameplatesync.<你的子域>.workers.dev/import" \
     -H "X-Import-Token: <刚才那个口令>" \
     --data-binary @profiles.json
```

没设 `IMPORT_TOKEN` 时 `/import` 直接返回 403，不会裸奔。

其实**不导入也行**：1.0.0.9 起插件改动配置会自动上云，
让每个人打开一次 `/npsync` 点个按钮就同步上去了。

## 验证

```bash
curl https://nameplatesync.<你的子域>.workers.dev/
# {"service":"NameplateSync","online":0,"profiles":0,"now":"..."}
```

协议层单测（不需要 wrangler）：

```bash
node test/protocol.test.mjs
```

## 免费额度够不够

| 项目 | 免费档 | 你的量（3~20 人） |
|---|---|---|
| Worker 请求 | 10 万/天 | 几千/天 |
| DO 请求 | 100 万/月 | 远低于 |
| DO 存储 | 5 GB | 每条 profile 几 KB，几十条也才几百 KB |

绰绰有余。唯一要注意的是**单条 profile 上限 96KB**（贴纸 Base64 最大 64KB，加 JSON 包装接近 90KB，卡在边缘）。
超了会返回 `profile too large`，日志里能看到。

## ⚠️ 一个必须实测的风险

`*.workers.dev` 这个域名在**中国大陆经常被 DNS 污染或阻断**。
你本机测能通（出口在香港），不代表你的玩家能通。

部署后**务必用玩家的网络**测一次：

```bash
curl -I https://nameplatesync.<你的子域>.workers.dev/
```

如果不能通，有两个出路：

1. **绑自有域名**（阿里云/腾讯云买的域名 + Cloudflare 代理）。比 `workers.dev` 稍好，但不保证。
2. **放弃 Workers，留在国内服务器**，改用 Caddy 加 TLS —— 这是我最推荐的：
   你现在的 `ws://111.230.152.180:5088/ws` 是**明文**，
   换 `wss://` 只需要 Caddy 两行配置，成本几乎为零，且国内玩家延迟最低。

## 回退

`Server/` 目录原样保留，随时可以退回 ASP.NET 版。两者数据格式一致（都是 `名字@服务器 → profile` 的 JSON）。

## 文件

```
server-worker/
  wrangler.toml           # DO 绑定 + migration
  package.json
  src/index.js            # Worker 入口，路由 /ws、/、/import
  src/room.js             # Durable Object：连接管理 + 广播 + 存储
  src/protocol.js         # 协议纯逻辑（可单测）
  test/protocol.test.mjs  # 10 个协议测试
```
