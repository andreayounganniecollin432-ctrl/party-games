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
11. **贴图底板模式下 `PlateStartHex` / `PlateEndHex` 无效**：`CustomPlateRenderer.Draw`
    有贴图时走 `DrawPlateTexture`（不传颜色），只有程序化路径才用起止色画渐变。
    `PlateGlowHex` 两边都有效（火焰粒子 + 边缘底光）。
    **已提供 `Configuration.PlateStyle`（0=贴图 / 1=程序化）切换**，UI 里叫「底板样式」，
    选程序化才能调起止色。改铭牌配色相关代码前先确认走的是哪条路径
12. **实心铭牌会盖住游戏原生 UI**（血条、小队、目标条）：`BackgroundDrawList` 在游戏 UI 之上，
    这是 ImGui 层的固有限制，D3D 层也解决不了（Present 时所有 UI 都已画完）。
    只能靠调偏移避开、或降低底板不透明度
13. **版本号有两个真相源**：`Plugin/NameplateSync.csproj` 的 `<Version>` 和
    `Plugin/NameplateSync.json` 的 `AssemblyVersion`。本地构建时 SDK 会用 csproj 覆盖源 json，
    但 **CI 那个 SDK 版本只复制、不覆盖** → 会打出「新代码 + 旧版本号」的包，
    然后 CI 的 Sync 步骤「以包内为准」把旧版本写回清单，把错误固化（1.0.2.9 就这样没发出去）。
    workflow 已在 Build 前加「Sync source manifest version from csproj」步骤兜住；
    **手动发版时也要自己同步这两个值**

## 当前状态

- **线上版本见 `Plugin/NameplateSync.csproj`**（main 已发版，玩家可用）
- **D3D11 渲染层已合入 main（1.0.3.1 起）**，默认关闭（`EnableD3DLayer = false`），
  开关在 `/npsync` 基础区。**实机验收仍未完成**，属于实验性功能
- 同步服务器：Cloudflare Workers（`wss://nameplatesync.sepia-storm.workers.dev/ws`）
- 自定义铭牌：配置已进 `NameplateProfile`，**参与同步**（别人能看到你的铭牌）

## 开发中：D3D11 渲染层（`feat/d3d-layer`）

**为什么做**：ImGui 只有 alpha blend、不能跑 shader，做不出 OW 那种发光/流体/后处理。
这一层 hook `IDXGISwapChain::Present`，在 ImGui 之后、真正 Present 之前插入自己的绘制。

已实现（提交 `b83b6bf`，2184 行）：

| 文件 | 职责 |
|---|---|
| `Plugin/Rendering/D3DRenderLayer.cs` | hook Present、每帧调度、失败熔断 |
| `Plugin/Rendering/D3DContext.cs` | 封装 device/context/尺寸/设备健康检查 |
| `Plugin/Rendering/RenderStateScope.cs` | RAII 状态保存恢复（要 Release 所有 Get 到的 COM） |
| `Plugin/Rendering/ShaderLibrary.cs` | 运行时编译 HLSL，失败返回 null |
| `Plugin/Rendering/IRenderPass.cs` | Pass 接口（Name/Enabled/Order/Initialize/Render） |
| `Plugin/Rendering/RenderPassRegistry.cs` | 注册排序 + 单 pass 异常隔离 |
| `Plugin/Rendering/Passes/TestTrianglePass.cs` | MVP：左上角画半透明三角 |

**状态**：编译 0 warning 0 error，静态抽查通过（绘制在 `orig()` 之前、BackBuffer 不跨帧缓存、
默认关闭时不 hook）。**还没实机验证。**

**实机验收标准（四条全过才算成立）**：
1. 勾选后左上角出现半透明三角
2. 游戏画面、血条、所有 ImGui 窗口的颜色/透明度/位置**完全不变**
3. 切分辨率、窗口↔全屏不卡死、不崩（ResizeBuffers 处理正确）
4. 取消勾选后完全恢复（零侵入）

**验收没过之前，不要把 `feat/d3d-layer` 合并到 main。**

## 本地测试（开发期不走发版）

> **用户约定：开发期只做本地更新，不要主动推 main 发版。**
>
> 标准流程：改代码 → `build-dev.ps1` → 用户拷到游戏机器测 → 用户明确说「发」之后，
> 才升版本号并推 main。**不要每改一次就 push main。**
>
> 例外：修复线上紧急问题（比如玩家完全用不了）可以先问一句再发。

```powershell
cd C:\Coral\dalamud-party-games
.\build-dev.ps1          # 编当前分支 → C:\Coral\output\NameplateSync-dev
```

产出 dll/json/deps 三个文件，整体拷到游戏机器 `%APPDATA%\XIVLauncher\devPlugins\NameplateSync\`，
重启游戏加载带 dev 标记的插件。正式版和 dev 版可共存，测试时先禁用正式版。

`-SkipBuild` 复用上次编译结果。

## 待办

- **D3D MVP 实机验收**（见上四条），通过后再做「三角 → 铭牌 HLSL」
- **铭牌底板改 9-slice 拉伸**：现在是整图拉伸，名字很长时两端会轻微变形
- **自定义铭牌的文字配色（暂停，等更先进的方案）**：
  目前 `CustomPlateRenderer.DrawStyledText` 是整个字串一个颜色，
  颜色来自 `ResolveStaticTextColor`（取色带第 1 格）+ 写死的 `shadowCol = 0xCC12061E`，
  **没有接 `EffectRenderer`**。所以开启自定义铭牌后，10 种字体特效和
  `FillMode` / `EdgeMode` 在铭牌里都不生效（普通名牌不受影响）。
  用户决定这块后期用更先进的方案重做，**暂时不要随手接上去**。
- 顺带清理：`Plugin.cs` 里有 `RequestNamePlateRedraw` / `RequestNameplateRedraw` 两个大小写不同的重复方法


