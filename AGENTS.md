# NameplateSync — Agent 上下文速览

> 给 AI agent 的项目索引。**新会话先读这一页，不要重新全量读代码。**
> 需要细节再按下面的路径去读具体文件。

## 一句话

FFXIV Dalamud 插件：改写玩家名牌（名字颜色/描边/特效/贴纸/粒子/自定义铭牌），
配置通过 WebSocket 同步给其他装了本插件的人。

## 构建

```powershell
dotnet build Plugin/NameplateSync.csproj -c Release -p:DalamudLibPath="C:\Coral\dalamud-party-games\_dl\dalamud-distrib\extracted\"
```

要求 **0 warning 0 error**。改完必须本地编译通过再提交。

## 目录 / 关键文件

| 路径 | 职责 |
|---|---|
| `Plugin/Plugin.cs` | 入口：装配、斜体字体加载、铭牌贴图加载、RequestRedraw 泵 |
| `Plugin/Services/NameplateService.cs` | 名牌更新回调 + 屏幕叠加层（贴纸 / 粒子 / 自定义铭牌） |
| `Plugin/Services/ColorHelper.cs` | Hex 转换、旧版 BuildStyledName（已转调 EffectRenderer） |
| `Plugin/Services/SyncClient.cs` | WebSocket 同步；反序列化后对 EffectId<0 做迁移 |
| `Plugin/Services/StickerManager.cs` | 贴纸纹理缓存（内置 + 自定义 PNG） |
| `Plugin/Effects/EffectRenderer.cs` | 10 种字体特效 → SeString；主色/描边两阶段；分层缓存 |
| `Plugin/Effects/EffectClock.cs` | 全局 double 秒时钟（每帧 Sample 一次） |
| `Plugin/Effects/Palette*.cs` | 色带：预设 / 自定义 / `SampleAt` 连续插值 |
| `Plugin/Effects/ParticleSystem.cs` | 9 种粒子 |
| `Plugin/Effects/CustomPlateRenderer.cs` | 自绘铭牌（贴图底板 + 火焰粒子 + 斜体字），**仅本地玩家** |
| `Plugin/Windows/ConfigWindow.cs` | 主窗口 + 自动同步指纹 `AutoSyncIfChanged` |
| `Plugin/Windows/EffectPanel.cs` | 特效面板（预览条 / 特效 / 配色预设 / 色盘 / 粒子） |
| `Plugin/Models/NameplateProfile.cs` | 玩家配置模型 + `Migrate()` |
| `Plugin/Configuration.cs` | 插件级配置 + 服务器地址迁移 |
| `specs/nameplate-fx-v2.md` | **权威施工规格书**，改动特效前先读对应章节 |
| `verify-release.ps1` | 发版体检：比对清单版本与包内版本 |
| `server-worker/` | Cloudflare Workers 版同步服务（Durable Object） |
| `Server/` | 旧 ASP.NET Core 同步服务（保留可回退） |

## 发版约定

- 版本号**只改** `Plugin/NameplateSync.csproj` 的 `<Version>`
- 推 `main` 会触发 CI：构建 → 打包 → 同步 `docs/pluginmaster.json` → 发 GitHub Pages
- **不要在特性分支上改版本号**，否则 merge 后会重复发版
- **不要手改** `docs/pluginmaster.json`（CI 负责同步）
- 分支命名：`feat/xxx`；改完推送分支，不要直接推 main

## 已知坑（踩过的，别重复踩）

1. `AddonNamePlate.NamePlateObjectArray` 是 `NamePlateObject*`（固定 100 槽位），**不是 span**，不能取 `.Length`
2. 隐藏 `handler.Name` 后 `nameText->Width` 变 0，`TryGetNamePlateScreenCenter` 的 `halfWidth` 会失效 —— 自定义铭牌就栽在这
3. 名牌文字**不支持 alpha**（游戏强制不透明），"呼吸/淡入淡出"只能用颜色明度实现
4. ImGui 的 `BackgroundDrawList` 画在游戏 UI **之上**，实心底板会盖住游戏原名字
5. API 15 **没有** `AddEllipseFilled`，用 `AddTriangleFilled` / `AddConvexPolyFilled`
6. `PushColorRgba(uint)` 要求 `0xAABBGGRR`（ABGR）小端格式，错了会红蓝互换且 alpha 由红通道决定
7. 遍历字符串必须用 `EnumerateRunes()`，`char` 会拆坏 emoji 代理对
8. `csproj` 里资源路径大小写要和磁盘一致（`Assets` 不是 `assets`，Linux CI 会区分）
9. `WorldToScreen` 内部**已含** `MainViewport.Pos`，外层再加会双倍偏移
10. `*.workers.dev` 在国内无代理网络下不可达（同步服务器要求玩家开代理）

## 当前状态

- 插件版本：见 `Plugin/NameplateSync.csproj`
- 同步服务器：Cloudflare Workers（`wss://nameplatesync.sepia-storm.workers.dev/ws`）
- 自定义铭牌：仅本地玩家生效，不参与同步

## 待办

- **铭牌底板改 9-slice 拉伸**：现在是整图拉伸，名字很长时两端会轻微变形。
- **自定义铭牌的文字配色（暂停，等更先进的方案）**：
  目前 `CustomPlateRenderer.DrawStyledText` 是整个字串一个颜色，
  颜色来自 `ResolveStaticTextColor`（取色带第 1 格）+ 写死的 `shadowCol = 0xCC12061E`，
  **没有接 `EffectRenderer`**。所以开启自定义铭牌后，10 种字体特效和
  `FillMode` / `EdgeMode` 在铭牌里都不生效（普通名牌不受影响）。
  用户决定这块后期用更先进的方案重做，**暂时不要随手接上去**。

