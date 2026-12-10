# NameplateSync 字体特效 v2 —— 施工规格书

> 交付对象：Antigravity
> 仓库：`andreayounganniecollin432-ctrl/party-games`，目录 `Plugin/`
> 目标版本：`1.1.0.0`
> 本文件是唯一实现依据。凡本节没写到的行为，按「不改变现有语义」处理。

---

## 0. 一句话目标

把现在的「两色渐变 / 彩虹」升级成 **色带（palette）+ 动画时钟** 驱动的字体特效系统：
**10 种字体特效**（见 §6.4，与枚举一一对应）、实时预览、色盘自定义颜色、**9 种粒子**（见 §8.1），
**并修掉流光播放中的可见中断**。

---

## 1. 先读这段：能力边界（很重要，不要超纲）

FFXIV 名牌文字是通过 `NamePlateGui` 的 `handler.Name = SeString` 改写的，**只能逐字符设置两样东西**：

| 能控制 | 手段 |
|---|---|
| 每个字符的主色 | `SeStringBuilder.PushColorRgba(...)` |
| 每个字符的描边色 | `SeStringBuilder.PushEdgeColorRgba(...)` |
| 字体 / 字号 / 对齐 | ❌ 不行 |
| 字符位移、旋转、缩放、字间距 | ❌ 不行 |
| 透明度 | ⚠️ SeString 支持 alpha，但游戏名牌会强制不透明，**不要依赖** |

所以：

- **所谓「波浪」是颜色沿文字方向流动形成的视觉波浪**，不是字符上下位移。写 UI 文案时不要承诺「文字跳舞」。
- **所谓「发光」是描边色 + 高饱和主色**，不是真正的辉光后处理。
- 任何需要真正位移/旋转/发光的效果，只能画在 `ImGui.GetBackgroundDrawList` 上（粒子/光晕层），那是叠加层，不属于字体本身。

Honorific 也是这个约束下做的，做法完全一样。

---

## 2. 现状代码地图

| 文件 | 现状职责 | 本次如何动 |
|---|---|---|
| `Plugin/Models/NameplateProfile.cs` | 玩家个性化配置（颜色、FlowMode、贴纸、粒子数） | 新增特效字段，旧字段保留做迁移 |
| `Plugin/Services/ColorHelper.cs` | `BuildStyledName()`：唯一的文字着色实现 | 抽成薄壳，转调新的 `EffectRenderer` |
| `Plugin/Services/NameplateService.cs` | 名牌更新 + 贴纸/粒子覆盖层 | 改用新渲染器；修坐标；粒子改插件式 |
| `Plugin/Windows/ConfigWindow.cs` | 配置 UI | 新增特效页 / 色盘 / 粒子 / 预览 |
| `Plugin/Services/StickerManager.cs` | 贴纸纹理缓存 | 不动 |
| `Plugin/Services/SyncClient.cs` | 配置上云 | 不动，但要注意 JSON 体积 |

现有配置字段（会同步到服务器）：

```csharp
public bool UseGradient;      // 是否渐变
public int FlowMode;          // 0 静态 / 1 双色往返 / 2 彩虹
public float FlowSpeed;       // 0.2 ~ 3.0
public bool EnableFancyFx;    // 星光粒子开关
public int SparkleCount;      // 4 ~ 24
public string StartColorHex;  // 起始色
public string EndColorHex;    // 结束色
public string GlowColorHex;   // 描边色
```

---

## 3. 缺陷 #1：流光「明显中断」——根因与修法

### 3.0 主因（审阅后修正）：名牌更新事件在玩家静止时根本不触发

> 这一条是 Antigravity 反编译 `Dalamud.dll`（`NamePlateGui.OnRequestedUpdateDetour`、
> `NamePlateUpdateHandler.IsUpdating`）核对出来的，比 3.1 的精度问题更致命。
> 它才是「明显**中断**」这个词最准确的解释：**流光不是变慢，是彻底停住，然后一跳**。

`INamePlateGui.OnNamePlateUpdate` **只在 `IsUpdating == true`（即 `(UpdateFlags & 1) != 0`）时触发**。
玩家站着不动、血量/状态没变化时，名牌不会被置脏，事件就不来 —— 颜色停在最后一帧，
直到镜头转动或状态变化才恢复，恢复瞬间直接跳到新相位。

现有的 `NameplateService` 只订阅了 `OnNamePlateUpdate` 这一个事件，
全工程从未调用 `INamePlateGui.RequestRedraw()`，也没有订阅 `OnDataUpdate`。

**修法（必做）**：只要有动画特效在视野内，就按目标刷新率**主动请求重绘**：

```csharp
// Plugin.OnDraw() 里调用，约 60Hz
private long lastRedrawMs;

private void PumpRedraws()
{
    if (EffectClock.ElapsedMs - lastRedrawMs < 16) return;   // 16ms ≈ 60Hz
    lastRedrawMs = EffectClock.ElapsedMs;
    if (nameplateService.HasAnimatedProfile)                 // 视野里有动画玩家才调
        namePlateGui.RequestRedraw();
}
```

`HasAnimatedProfile` 由 `NameplateService` 在每帧解析 profile 时维护：当前视野内是否存在
`EffectId` 属于动画类（`GradientWave / GradientPulse / Rainbow / Aurora / Neon / Fire / Ice / Fade`）的玩家。
没有动画玩家时**不要**调 `RequestRedraw`，别白烧帧。

**验收**：站着不动盯自己的名牌看 30 秒，流光必须一直在走。

### 3.1 根因 A：`Environment.TickCount64` 转 float，精度随开机时间劣化

`ColorHelper.BuildStyledName()` 第 94 行：

```csharp
float timePhase = (float)((Environment.TickCount64 / 1000.0) * Math.Clamp(flowSpeed, 0.1f, 5.0f));
```

`TickCount64` 是**开机以来的毫秒数**，会一直变大。`float` 只有 24 位尾数：

| 开机时长 | 秒数 | float 在该量级的精度 | 后果 |
|---|---|---|---|
| 1 小时 | 3.6e3 | ~0.000244 s | 正常 |
| 1 天 | 8.6e4 | ~0.0078 s | 轻微顿挫 |
| 10 天 | 8.6e5 | ~0.0625 s | **每秒只更新 16 次，肉眼可见跳格** |
| 30 天 | 2.6e6 | ~0.25 s | **几乎冻住，然后突然跳一格** |

这解释了为什么「有时候流畅、有时候卡、隔几天更明显」。

### 3.2 根因 B：`MathF.Sin` 往返让速度在端点归零

```csharp
float pos = (i / (float)Math.Max(4, text.Length)) - timePhase * 0.45f;
float t   = 0.5f + 0.5f * MathF.Sin(pos * MathF.PI * 2f);
var fgRgb = Vector3.Lerp(startRgb, endRgb, t);
```

`sin` 在峰值/谷值处导数为 0，色带在这里「停一下再往回走」，视觉上就是一个周期性顿点。
Honorific 不用 sin，它用**色带取模**（首尾同色 → 天然无缝、方向恒定）。

### 3.3 根因 C：按文字长度归一化，短名字几乎不动

```csharp
i / (float)Math.Max(4, text.Length)
```

名字只有 2~3 个字时，整段相位跨度接近 0 → 整段同色，偶尔整体跳变一次，看起来像「闪一下」。

### 3.4 根因 D：每帧多次采样时钟

`BuildStyledName` 被每个名牌各调一次，每次重新读 `TickCount64`。同一帧内不同玩家的相位不一致，快速转动视角时相邻名牌的流动不同步，观感像「错帧」。

### 3.5 修复方案：连续相位 + 色带插值（**不要**用整数步进）

> **审阅修正**：我最初写的「照抄 Honorific 的整数步进」（`ms / 15` 取整再乘 speed）**不行**：
> ① 先整除 15 再乘非整数 speed，步长会在 +1/+2 之间交替；
> ② 15ms 步进和 60Hz（16.67ms）会拍频，周期性连跳 2 格；
> ③ 低速（0.2x）时掉到约 13Hz，肉眼就是一顿一顿。
>
> 正确做法是**用 double 算连续相位，再对相邻两格做插值**：刷新率再低，颜色也是连续的。

`Plugin/Effects/EffectClock.cs`：

```csharp
using System.Diagnostics;

namespace NameplateSync.Effects;

/// <summary>
/// 全局特效时钟。double 秒，永不失精度；每帧只采样一次，同帧内所有名牌共享同一相位。
/// </summary>
public static class EffectClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();

    /// <summary>自插件加载起的毫秒数。</summary>
    public static long ElapsedMs { get; private set; }

    /// <summary>自插件加载起的秒数（double）。所有相位计算只用这个。</summary>
    public static double Seconds => ElapsedMs / 1000.0;

    /// <summary>在 Plugin.OnDraw() 开头调用，每帧一次。</summary>
    public static void Sample() => ElapsedMs = Watch.ElapsedMilliseconds;
}
```

取色放在 `Palette` 上，**连续采样 + 插值**：

```csharp
/// <summary>
/// 连续取色：把相位映射到色带上的浮点位置，再对相邻两格插值。
/// 这是消除跳格的关键 —— 帧率再低，颜色也是连续的。
/// </summary>
/// <param name="seconds">EffectClock.Seconds</param>
/// <param name="speed">速度倍率 0.1~5.0</param>
/// <param name="charOffset">字符偏移。Wave 传字符下标 i，Pulse 传 0</param>
/// <param name="stepsPerSecond">每秒走过多少格色带，建议 8~20</param>
public Vector3 SampleAt(double seconds, float speed, int charOffset, float stepsPerSecond = 12f)
{
    if (Length < 2) return Vector3.Zero;

    double pos = seconds * speed * stepsPerSecond + charOffset;   // 浮点格位置
    int i0 = (int)Math.Floor(pos);
    float f = (float)(pos - i0);                                  // [0,1) 小数部分
    int a = Mod(i0, Length);
    int b = Mod(i0 + 1, Length);

    var c0 = new Vector3(Colours[a, 0], Colours[a, 1], Colours[a, 2]) / 255f;
    var c1 = new Vector3(Colours[b, 0], Colours[b, 1], Colours[b, 2]) / 255f;
    return Vector3.Lerp(c0, c1, f);
}

private static int Mod(int v, int m) { var r = v % m; return r < 0 ? r + m : r; }
```

调用约定：

- `Plugin.OnDraw()` 开头 `EffectClock.Sample();`（每帧一次）
- **禁止**再出现 `Environment.TickCount64` / `DateTime.Now` 作为动画时间源
- **禁止**把毫秒当秒用：所有 `sin(t * k)` 里的 `t` 必须是 `EffectClock.Seconds`（见 §7.1 的修正）

**验收**：把游戏放置 30 分钟后，流光仍然平滑；速度为 1.0 时肉眼看不到跳格。

---

## 4. 缺陷 #2：贴纸/粒子坐标不是真正的屏幕坐标

`NameplateService.TryGetNamePlateScreenCenter()` 现在这样算：

```csharp
float nx = (root->AtkResNode.X + nameText->AtkResNode.X) * scale;
```

`AtkResNode.X/Y` 是**相对父节点的局部坐标**，乘 `scale` 之后仍然不是屏幕坐标（少了 addon 根节点偏移和节点链变换）。所以贴纸会随视角/UI 缩放漂移，只能靠 `OverlayOffsetX/Y` 手动凑。

`AtkResNode` 有现成的 `ScreenX` / `ScreenY`（`float`），是渲染管线算好的最终屏幕位置，直接读：

```csharp
// 统一约定：本方法返回「ImGui 绝对坐标」，外层 drawList 直接用，不要再加 vp.Pos。
var nameText = npObj.NameText;
if (nameText == null || !nameText->AtkResNode.IsVisible())
    return false;                        // 名牌不可见 → 不画，绝不悬空

float nx = nameText->AtkResNode.ScreenX + vp.Pos.X;
float ny = nameText->AtkResNode.ScreenY + vp.Pos.Y;

// 宽度：优先用名牌对象自己的 TextW（游戏已算好文本宽），再乘累计缩放
float textW = npObj.TextW > 0 ? npObj.TextW : nameText->AtkResNode.Width;
float nw = textW * addon->Scale * nameText->AtkResNode.ScaleX;
float nh = nameText->AtkResNode.Height * addon->Scale * nameText->AtkResNode.ScaleY;

center    = new Vector2(nx + nw * 0.5f, ny + nh * 0.5f);
halfWidth = Math.Max(16f, nw * 0.5f);
return true;
```

`AtkComponentNode` 兜底分支同样改用 `root->AtkResNode.ScreenX/ScreenY`。

保留 `OverlayOffsetX/Y` 作为用户的**微调**手段，但默认值应改成 `0`。

> **坐标系统一（审阅指出这里原本会双倍偏移）**：
>
> - `GameGui.WorldToScreen` **内部已经加过 `MainViewport.Pos`**；
>   `AtkResNode.ScreenX/ScreenY` 是游戏客户区坐标，**不含** `vp.Pos`。
>   两者混在一个函数里返回，必须统一成同一种坐标系：
>   - AtkRes 分支：`+ vp.Pos`
>   - WorldToScreen 分支：**不再加**（它已经含了）
>   - 外层 `DrawStickersOverlay`：**删掉 `vp.Pos.X +` / `vp.Pos.Y +`**，直接用返回值
>
> - **名牌不可见时直接 `return false` 跳过绘制**，不要回退到
>   `WorldToScreen(pc.Position + (0, 1.55f, 0))` —— 那会在没有名牌的地方画一个悬空贴纸，
>   而且固定 `1.55f` 对拉拉肥 / 鲁加 / 坐骑的身高都不准。
>   只有在 `ScreenX == 0 && ScreenY == 0`（节点刚创建、位置未初始化）时才允许短暂兜底 1~2 帧。
>
> - 有效性判断用 **`||`**（单轴越界也要判），范围用 `MainViewport.Size`，不要用 `DisplaySize * 2`：
>
>   ```csharp
>   var size = ImGuiHelpers.MainViewport.Size;
>   if (nx < -size.X || ny < -size.Y || nx > size.X * 2f || ny > size.Y * 2f) return false;
>   ```
>
> **验收时必须实测四种情况**：① UI 缩放 100/150/200%；② 名牌在屏幕边缘（被钳制）；
> ③ 刚进入视野的玩家（节点刚出现）；④ 窗口模式且窗口不在 (0,0)（验证没有双倍 `vp.Pos`）。
> 四种都对才算修好。
>
> 如果实测仍有固定偏移，再补按 `addon->Scale` 的校正系数，**不要**用 `OverlayOffsetX/Y` 去补
> （那是给用户微调用的）。

---

## 5. 新架构

```
NameplateProfile (配置)
   │
   ├── EffectId ──────► TextEffectRegistry ──► EffectRenderer ──► SeString ──► handler.Name
   │                                              ▲
   ├── PaletteId / CustomPalette ─► Palette ──────┘
   │                                              │
   └── ParticleKind ──► ParticleSystem ──► ImGui BackgroundDrawList（叠加层）
                              ▲
                        EffectClock
```

四个新概念：

1. **Palette（色带）**：`byte[N,3]` 颜色条，N 默认 64。所有特效都从色带取色，只是取法不同。
2. **TextEffect（特效）**：决定「怎么取色」——固定步进、按字符偏移、整段同步、亮度调制……
3. **EffectClock（时钟）**：全局唯一时间源，整数步进。
4. **ParticleSystem（粒子）**：与字体解耦，独立绘制层。

---

## 6. 数据结构

### 6.1 新建 `Plugin/Effects/Palette.cs`

```csharp
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NameplateSync.Effects;

/// <summary>色带：一串 RGB，循环使用（首尾应同色，保证流动无缝）。</summary>
public sealed class Palette
{
    public const int DefaultSteps = 64;

    public string Name { get; init; } = "Custom";
    public byte[,] Colours { get; }   // [N,3]

    public Palette(string name, byte[,] colours)
    {
        Name = name;
        if (colours.GetLength(0) < 2) throw new ArgumentException("色带至少 2 格");
        Colours = colours;
    }

    public int Length => Colours.GetLength(0);

    public (byte R, byte G, byte B) At(int index)
    {
        var i = index % Length;
        if (i < 0) i += Length;
        return (Colours[i, 0], Colours[i, 1], Colours[i, 2]);
    }

    public uint RgbaAt(int index) => PaletteUtil.ToRgba(At(index));

    /// <summary>由若干「色节点」生成色带。节点按 Position(0~1) 排序，首尾自动闭合。</summary>
    public static Palette FromStops(IReadOnlyList<ColourStop> stops, int steps = DefaultSteps, string name = "Custom")
        => PaletteUtil.BuildFromStops(stops, steps, name);
}

/// <summary>色节点：位置 0~1 + 颜色。</summary>
public readonly record struct ColourStop(float Position, Vector3 Colour);
```

### 6.2 新建 `Plugin/Effects/PaletteUtil.cs`

```csharp
public static class PaletteUtil
{
    public static uint ToRgba((byte R, byte G, byte B) c) =>
        ((uint)0xFF << 24) | ((uint)c.B << 16) | ((uint)c.G << 8) | c.R;

    public static Vector3 Lerp(Vector3 a, Vector3 b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    /// <summary>HSV 插值，避免颜色穿灰（彩虹类特效必须用这个，不要用 RGB 插值）。</summary>
    public static Vector3 LerpHue(Vector3 a, Vector3 b, float t);

    public static Palette BuildFromStops(IReadOnlyList<ColourStop> stops, int steps, string name);
    public static Palette BuildTwoColour(Vector3 a, Vector3 b, int steps);  // 首尾同色，用于 Wave
    public static Palette BuildRainbow(int steps, float saturation = 0.72f, float value = 1f);
}
```

`BuildTwoColour` 必须是 **a → b → a** 的往返色带（像 Honorific 的 dual colour：`00000 a, 10000 a, 23000 b, 43435 b, 55535 a`），这样取模时首尾都落在 a，循环处不会有硬边。

### 6.3 色带预设 `Plugin/Effects/PalettePresets.cs`

从 Honorific 抄 14 套（base64 原样可用，解码方式见其 `GradientStyle.Decode`），至少实现这 10 套：

| Id | 名称 | 风格 |
|---|---|---|
| `pride` | Pride Rainbow | 全色相循环 |
| `pastel` | Pastel Rainbow | 淡彩 |
| `dark_rainbow` | Dark Rainbow | 暗色彩虹 |
| `cherry` | Cherry Blossom | 粉紫花 |
| `golden` | Golden | 鎏金 |
| `bw` | Black & White | 银白 |
| `nonbinary` | Non-binary | 黄白紫黑 |
| `trans` | Transgender | 蓝粉白 |
| `black_red` | Black & Red | 黑红 |
| `black_blue` | Black & Blue | 黑蓝 |

每套都生成两个变体：`(Wave)` 和 `(Pulse)`，与 Honorific 一致。

> 数据源：`https://github.com/Caraxi/Honorific` 的 `Gradient/GradientSystem.cs` 顶部 `ColourSets` 列表，都是 base64 的 `byte[N*3]`。

### 6.4 特效枚举 `Plugin/Effects/TextEffect.cs`

```csharp
public enum TextEffect
{
    Static = 0,          // 纯色（取色带第 0 格）
    Gradient = 1,        // 静态渐变：字符位置映射到色带
    GradientWave = 2,    // 波浪流光：时间 + 字符下标
    GradientPulse = 3,   // 呼吸脉冲：时间，整段同步
    Rainbow = 4,         // 彩虹循环：HSV 连续
    Aurora = 5,          // 极光：波浪 + 亮度/饱和度调制
    Neon = 6,            // 霓虹：高饱和主色 + 亮描边
    Fire = 7,            // 火焰：向上流动 + 随机抖动
    Ice = 8,             // 冰晶：冷色 + 低频闪烁
    Fade = 9,            // 呼吸淡入淡出
}
```

### 6.5 配置扩展 `NameplateProfile.cs`

**追加**（旧字段全部保留，供迁移）：

```csharp
/// <summary>特效（TextEffect 枚举值）。-1 表示使用旧字段推导。</summary>
public int EffectId { get; set; } = -1;

/// <summary>预设色带 id（PalettePresets）。null/空 表示用自定义色带或旧字段。</summary>
public string? PaletteId { get; set; }

/// <summary>自定义色节点（最多 8 个），格式 "#RRGGBB"。为空则不用。</summary>
public string[]? CustomPaletteHexes { get; set; }

/// <summary>粒子类型（ParticleKind 枚举值）。</summary>
public int ParticleKindId { get; set; } = 0;

/// <summary>粒子大小倍率 0.5 ~ 2.0</summary>
public float ParticleScale { get; set; } = 1.0f;

/// <summary>粒子颜色是否跟随色带（false = 用 StartColorHex 单色）</summary>
public bool ParticleFollowPalette { get; set; } = true;

/// <summary>描边发光强度 0 ~ 1（映射到 SeStringDrawParams.EdgeStrength 只影响预览；
/// 实际名牌靠 EdgeColor 亮度实现）</summary>
public float EdgeStrength { get; set; } = 0.6f;
```

**迁移规则**（在 `NameplateProfile` 里加 `Migrate()`，`Plugin.Load` 后调一次）：

```csharp
public void Migrate()
{
    if (EffectId >= 0) return;                    // 已经是新配置

    EffectId = FlowMode switch
    {
        2 => (int)TextEffect.Rainbow,
        1 => (int)TextEffect.GradientWave,
        _ => UseGradient ? (int)TextEffect.Gradient : (int)TextEffect.Static,
    };

    if (string.IsNullOrEmpty(PaletteId))
        PaletteId = FlowMode == 2 ? "pride" : null;   // null = 用 Start/End 两色生成

    // 粒子：旧逻辑是 `EnableFancyFx && FlowMode > 0` 才画星光，等价迁移成 Sparkle。
    // 迁移后 `EnableFancyFx` 字段保留但**不再被读取**，唯一开关是 ParticleKindId。
    ParticleKindId = (EnableFancyFx && FlowMode > 0)
        ? (int)ParticleKind.Sparkle
        : (int)ParticleKind.None;
}
```

---

## 7. 渲染器 `Plugin/Effects/EffectRenderer.cs`

**这是本次最核心的文件。** 把 `ColorHelper.BuildStyledName` 的逻辑搬过来并重写。

```csharp
using System.Buffers;
using System.Text;

public static class EffectRenderer
{
    /// <summary>主入口：生成带颜色的 SeString。每帧调用。</summary>
    public static SeString Build(string text, NameplateProfile p, Palette palette)
    {
        if (string.IsNullOrEmpty(text)) return SeString.Empty;

        // 远端旧版本玩家的 Profile 可能还没迁移过，这里兜底，避免 (TextEffect)(-1) 越界
        if (p.EffectId < 0) p.Migrate();

        var effect = (TextEffect)p.EffectId;

        // 按 Rune 数分配，不是 char 数：emoji 占 2 个 char，按 char 分配会错位
        int n = 0;
        foreach (var _ in text.EnumerateRunes()) n++;
        if (n == 1) return BuildFlat(text, palette, p);

        int[]? rented = null;
        Span<uint> fg, edge;
        if (n <= 96)
        {
            fg   = stackalloc uint[n];
            edge = stackalloc uint[n];
        }
        else
        {
            rented = ArrayPool<int>.Shared.Rent(n * 2);
            fg   = System.Runtime.InteropServices.MemoryMarshal.Cast<int, uint>(rented.AsSpan(0, n));
            edge = System.Runtime.InteropServices.MemoryMarshal.Cast<int, uint>(rented.AsSpan(n, n));
        }

        try
        {
            Compute(effect, text, p, palette, fg, edge);   // 按 Rune 下标写入
            return Emit(text, fg, edge);
        }
        finally
        {
            if (rented != null) ArrayPool<int>.Shared.Return(rented);
        }
    }
}
```

### 7.1 取色表（每种特效的算法）

设 `t = EffectClock.Seconds`（**秒，不是毫秒**）、`speed = clamp(p.FlowSpeed, 0.1f, 5f)`、
`N = palette.Length`、`i` = 该字符的 Rune 下标。

所有随时间变化的特效都走 `Palette.SampleAt(t, speed, offset, stepsPerSecond)`（连续相位 + 插值，见 §3.5）。

| 特效 | 主色 | 描边 | 备注 |
|---|---|---|---|
| `Static` | `SampleAt(0, speed, 0)` | 主色 × 0.45 | 全段同色 |
| `Gradient` | 静态线性：`SampleAt(0, 0, i * N / n)` | 主色 × 0.45 | 不随时间动，不乘 speed |
| `GradientWave` | `SampleAt(t, speed, i, 12)` | `SampleAt(t, speed*0.6f, i, 12)` × 0.45 | Honorific Wave |
| `GradientPulse` | `SampleAt(t, speed, 0, 12)` | 同索引 × 0.45 | Honorific Pulse，整段同步 |
| `Rainbow` | `HsvToRgb((i * 0.08 - t * speed * 0.15) mod 1)` | 主色 × 0.45 | `t` 是秒；不依赖色带 |
| `Aurora` | `SampleAt(t, speed, i, 10)` × `(0.75 + 0.25*sin(t*1.2 + i*0.5))` | 主色 × 0.45 | 波浪 + 亮度呼吸 |
| `Neon` | `SampleAt(t, speed, 0, 6)` 提到饱和 1.0 | 主色 × 1.4（可 >1，会 clamp） | 主色饱和、描边更亮 |
| `Fire` | `SampleAt(-t, speed, i * 3, 10)`（负相位 = 反向/向上） | 主色 × 0.45 | **必须乘 speed** |
| `Ice` | `SampleAt(t, speed * 0.4f, i, 6)` | 白偏冷 × (0.85~1.0 呼吸) | 闪烁用**描边亮度**，禁止用 alpha |
| `Fade` | `SampleAt(t, speed, 0, 8)` × (0.55 + 0.45*sin(t*2)) | 主色 × 0.45 | 明暗呼吸用颜色亮度，**不用 alpha** |

「主色 × 0.45」= `Vector3 * 0.45f`，与现状 `edgeRgb = Lerp(baseGlow, fg*0.45f, 0.4f)` 保持一致。

**审阅修正的三条铁律**：

1. **秒 vs 毫秒**：所有 `sin(...)`、`t * k` 里的 `t` 必须是 `EffectClock.Seconds`。
   原方案把 `ElapsedMs`（毫秒）直接乘 `0.18 / 0.8 / 2`，会变成每秒 180 / 127 / 318 圈的高频频闪。
2. **禁止依赖 alpha**：游戏名牌强制不透明（见 §1），`Ice`/`Fade` 的「呼吸」要用颜色明度实现。
3. **`Fire` 不能忽略 `speed`**，否则滑杆对它无效。

### 7.2 输出 SeString

```csharp
private static SeString Emit(string text, ReadOnlySpan<uint> fg, ReadOnlySpan<uint> edge)
{
    var lb = new Lumina.Text.SeStringBuilder();
    int i = 0;
    foreach (var rune in text.EnumerateRunes())   // 必须是 Rune：char 会把 emoji 拆成两个代理项
    {
        var c = fg[i];
        // 用四参重载，彻底绕开 uint 字节序（0xAABBGGRR）问题，也避免和旧 RgbToRgbaUInt 混用
        lb.PushColorRgba((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));

        var e = edge[i];
        lb.PushEdgeColorRgba((byte)e, (byte)(e >> 8), (byte)(e >> 16), (byte)(e >> 24));

        lb.Append(rune);          // 若 API 无 Append(Rune) 重载，则用 lb.Append(rune.ToString())
        lb.PopEdgeColor();
        lb.PopColor();
        i++;
    }
    return SeString.Parse(lb.GetViewAsSpan());
}
```

> **审阅修正**：原稿写了「用 rune 遍历」的注释，但代码是 `foreach (var c in text)` —— 那遍历的是
> UTF-16 `char`，`AppendChar(代理项)` 在 Lumina 内部经 `Rune.TryCreate` 失败后会替换成 `U+FFFD`。
> 必须真的改成 `EnumerateRunes()` + `Append(Rune)`，`fg/edge` 的长度也按 Rune 数算。

### 7.3 缓存（审阅后重新设计）

原稿的「按 `t / 50ms` 分片缓存」是**反效果**的：15ms 步进配 50ms 缓存，每次重算直接跨 3~4 格，
等于自己制造了 20Hz 的跳格。**缓存的时间粒度必须 ≤ 一帧，或者干脆不含时间。**

正确的分层：

```csharp
// 1) 静态特效（Static / Gradient）：只要文本和配置不变，就永远复用。
//    这一层能吃掉绝大多数玩家 —— 大厅里 20 个人通常只有几个在动。
private static readonly Dictionary<StaticKey, SeString> StaticCache = new();

// 2) 动画特效：每帧必须重算（颜色在变），只在「同一帧内」复用。
//    key 里带帧号，帧号变了自然 miss；每 120 帧清一次，防泄漏。
private static readonly Dictionary<(StaticKey Key, long Frame), SeString> AnimatedCache = new();

private readonly record struct StaticKey(
    string Text, int EffectId, ulong PaletteHash, int SpeedBucket, int EdgeBucket);
```

要点：

- `StaticKey` **必须含 `Text`**（原稿没含，玩家改名后颜色不更新）。
- `SpeedBucket = (int)(p.FlowSpeed * 10)`、`EdgeBucket = (int)(p.EdgeStrength * 10)`，把浮点转成离散 key，
  避免浮点哈希不稳定。
- `PaletteHash` 用色带内容的 FNV-1a（不是 `palette.Id`，自定义色带没有 Id）。
- `AnimatedCache` 的 key 用 `EffectClock.ElapsedMs / 16` 作为帧号（16ms 一帧），**不要用 50ms**。
- 每帧结尾 `if (frame % 120 == 0) AnimatedCache.Clear();`。

预期分配量：20 人同屏、其中 5 人开动画 → `5 × 60 = 300` 次/秒 SeString 重建，
静态的 15 人 0 开销。原稿假设的「1200 次/秒」是没区分动静的结果。

---

## 8. 粒子系统

### 8.1 枚举 `Plugin/Effects/ParticleKind.cs`

```csharp
public enum ParticleKind
{
    None = 0,
    Sparkle = 1,     // 四角星光（现有，保留）
    Dust = 2,        // 光尘（现有圆点，独立出来）
    Fireflies = 3,   // 萤火虫：缓慢漂浮 + 呼吸闪烁 + 暖色
    Bubbles = 4,     // 泡泡：上升 + 描边高光
    Petals = 5,      // 樱花瓣：旋转下落 + 左右摆动
    Snow = 6,        // 雪花：下落 + 细碎
    Embers = 7,      // 余烬：上升加速 + 渐暗
    Orbit = 8,       // 星环：绕名字椭圆轨道 + 拖尾
    Aura = 9,        // 光晕：名字周围呼吸圆环
}
```

### 8.2 统一绘制接口 `Plugin/Effects/ParticleSystem.cs`

```csharp
public static class ParticleSystem
{
    public struct EmitContext
    {
        public ImDrawListPtr DrawList;
        public Vector2 Center;      // 名牌中心（屏幕坐标，已含 vp.Pos）
        public float HalfWidth;
        public float Scale;
        public NameplateProfile Profile;
        public Palette Palette;
        public float Time;          // EffectClock.ElapsedMs / 1000f
    }

    public static void Draw(in EmitContext ctx, ParticleKind kind);
}
```

实现要求：

- 每个粒子用**确定性伪随机**（`hash(i)`），不要用 `Random`，否则每帧抖动。
- 生命周期用 `(t * speed + seed) % 1`，粒子淡入淡出的 alpha = `sin(life * PI)`。
- 所有粒子限制在 `ctx.Center ± (HalfWidth + 32, 24)` 的包围盒内，超出跳过。
- 总量上限：`count ≤ 24`，且**全局**同屏粒子 ≤ `24 * 8 = 192`（后面的玩家降级为 `Sparkle` 或跳过）。

各粒子公式（关键部分）：

| Kind | 运动 | 绘制 |
|---|---|---|
| `Fireflies` | `x = cx + sin(t*0.4+seed*7)*halfW`, `y = cy + sin(t*0.3+seed*11)*14` | 小圆 + 外圈淡光晕（两个 `AddCircleFilled`，半径 1.6 / 3.2，alpha 0.9 / 0.25） |
| `Bubbles` | `y = cy + 20 - life*40`，`x` 轻微摆动 | `AddCircle` 描边 + 左上角高光小圆 |
| `Petals` | 下落 + `x += sin(t*2+seed)*6` + 旋转 | **API 15 没有 `AddEllipseFilled`**。用 `AddConvexPolyFilled` 传 6~8 个顶点自己构造花瓣（顶点按 rotation 旋转），或退化成两个 `AddTriangleFilled` |
| `Snow` | 下落，`x` 细摆 | `AddCircleFilled` 半径 1~2，白偏青 |
| `Embers` | 上升且加速（`life^1.6`），亮度衰减 | 小圆，颜色从色带暖端插值到暗红 |
| `Orbit` | `angle = t*1.2 + seed*2π`，椭圆 `a=halfW+14, b=8` | 圆点 + 前 3 帧位置的拖尾（`AddCircleFilled` 递减 alpha） |
| `Aura` | 固定 | `AddCircle` 大半径呼吸描边 + 内部极淡填充 |

### 8.3 接入点

`NameplateService.DrawStickersOverlay()` 里，把现在的 `DrawSparklesFx(...)` 换成：

```csharp
if (profile.ParticleKindId > 0)
{
    ParticleSystem.Draw(new ParticleSystem.EmitContext {
        DrawList = drawList,
        Center = new Vector2(cx, cy),
        HalfWidth = halfWidth,
        Scale = profile.ParticleScale,
        Profile = profile,
        Palette = palette,
        Time = EffectClock.ElapsedMs / 1000f,
    }, (ParticleKind)profile.ParticleKindId);
}
```

> 现在 `DrawSparklesFx` 只在 `EnableFancyFx && FlowMode > 0` 时触发。新逻辑改为 **`ParticleKindId > 0` 独立开关**，不再和字体特效绑定。

---

## 9. 预览

### 9.1 用 Dalamud 自带的 SeString 渲染器

已确认可用（Dalamud API 15）：

```csharp
using Dalamud.Interface.ImGuiSeStringRenderer;   // SeStringDrawParams
using Dalamud.Interface.Utility;                 // ImGuiHelpers

ImGuiHelpers.SeStringWrapped(
    seString.Encode(),
    new SeStringDrawParams
    {
        Color      = 0xFFFFFFFF,                 // 不覆盖 SeString 自带颜色
        Font       = UiBuilder.DefaultFont,
        FontSize   = UiBuilder.DefaultFontSizePx * 1.6f,
        WrapWidth  = float.MaxValue,
        EdgeStrength = profile.EdgeStrength,
        Edge       = true,                       // struct 默认 Edge=false，要显式开
    });
```

要点：

- **必须用和名牌完全相同的 `EffectRenderer.Build()` 产出**，否则预览和实际不一致（这是 Honorific 容易犯的错）。
- 预览每帧重算（颜色在变），静态特效走 §7.3 的静态缓存，动画特效每帧重算（**不要**加 50ms 分片，见 §7.3 的修正）。
- `SeStringDrawParams` 是 struct，默认 `Edge = false`；如果预览的 SeString 里没有 `PushEdgeColorRgba`，
  要显式写 `Edge = true` 才能看到默认描边。
- 预览区放在窗口顶部固定位置，横跨整行，背景画一个深色圆角底（方便看浅色特效）。
- 再画一行「贴纸 + 粒子」的预览：用 `drawList.AddImage` 和 `ParticleSystem.Draw` 画在预览文字两侧。

### 9.2 预览控件 `Plugin/Windows/EffectPreview.cs`

```csharp
public static class EffectPreview
{
    /// <summary>在当前位置画一块预览面板。</summary>
    /// <returns>SeStringDrawResult（含 Clicked），不要写成 void 却在注释里说返回点击状态。</returns>
    public static SeStringDrawResult Draw(NameplateProfile profile, Palette palette, string sampleText);
}
```

尺寸建议：高度 `FontSize * 2.2`，圆角 6px，背景 `0x33000000`，1px 描边 `0x33FFFFFF`。

---

## 10. 色盘 UI

### 10.1 布局（`ConfigWindow` 的「名称与颜色」页重构）

```
┌─ 名称与颜色 ──────────────────────────────────────────┐
│ 自定义显示名称  [________________]                     │
│                                                        │
│ ┌ 预览 ──────────────────────────────────────────────┐ │
│ │      ✦  珊瑚珊瑚珊瑚  ✦                            │ │
│ └────────────────────────────────────────────────────┘ │
│                                                        │
│ 字体特效  [ 波浪流光 ▾ ]      速度 [──●───] 1.0x       │
│                                                        │
│ 色带      [ 自定义 ▾ ]  [预设色块预览条──────]         │
│ ├ 色节点 ① ■ #FF9EBB  @ 0%    [色盘]  [删除]          │
│ ├ 色节点 ② ■ #9ED8FF  @ 100%  [色盘]  [删除]          │
│ └ [+ 添加色节点]  [一键彩虹] [重置]                    │
│                                                        │
│ 描边发光  [色盘]     边缘强度 [──●──]                  │
└────────────────────────────────────────────────────────┘
```

### 10.2 色盘实现

- 每个色节点用 `ImGui.ColorEdit3("##c0", ref vec, ImGuiColorEditFlags.NoInputs)`，ImGui 自带色轮/色板/调色盘，**这就是「按色盘自定义」**。
- 色节点位置用 `ImGui.SliderFloat("位置", ref pos, 0f, 1f, "%.0f%%")`。
- 色带预览条：一行 `AddRectFilled` × 每像素，或用 `AddRectFilledMultiColor` 分段。
- 添加节点时，默认颜色取当前位置插值色，位置取中点。
- 节点数上限 8（同步 JSON 体积考虑）。
- 提供 3 个快捷按钮：
  - `一键彩虹` → 8 个节点均匀分布全色相
  - `两色渐变` → 2 个节点（A→B→A，自动往返）
  - `重置` → 回到 `#FF9EBB → #9ED8FF`

### 10.3 色带 → 配置的持久化

`CustomPaletteHexes` 存 `string[]`，每项 `#RRGGBB@100`（`@` 后是 0~100 的位置百分比）。
**必须存位置** —— 否则 §10.2 的位置滑块拖了不生效，用户会以为坏了。

```csharp
static string Encode(ColourStop s) =>
    $"{ColorHelper.Vector3ToHex(s.Colour)}@{MathF.Round(s.Position * 100f):0}";

static ColourStop Decode(string raw, int index, int total)
{
    var at = raw.LastIndexOf('@');
    var hex = at > 0 ? raw[..at] : raw;
    // 没有 @ 的旧数据按索引等分，保证向前兼容
    var pos = at > 0 && float.TryParse(raw[(at + 1)..], out var v)
        ? Math.Clamp(v / 100f, 0f, 1f)
        : index / (float)Math.Max(1, total - 1);
    return new ColourStop(pos, ColorHelper.HexToVector3(hex));
}
```

体积：最多 8 个节点 × 约 12 字符 = 96 字符，同步不受影响。
解码后按 `Position` 升序排序，再交给 `Palette.FromStops`。

---

## 11. 文件改动清单

### 新增

| 文件 | 内容 |
|---|---|
| `Plugin/Effects/EffectClock.cs` | 全局时钟 + double 秒相位 |
| `Plugin/Effects/Palette.cs` | 色带数据结构 + `ColourStop` + `SampleAt` |
| `Plugin/Effects/PaletteUtil.cs` | 色带构建 / HSV 插值 / 转 RGBA |
| `Plugin/Effects/PalettePresets.cs` | 10~14 套预设色带 |
| `Plugin/Effects/TextEffect.cs` | 特效枚举 |
| `Plugin/Effects/EffectRenderer.cs` | **核心**：特效 → SeString，分层缓存（§7.3） |
| `Plugin/Effects/ParticleKind.cs` | 粒子枚举 |
| `Plugin/Effects/ParticleSystem.cs` | **核心**：9 种粒子绘制 |
| `Plugin/Windows/EffectPreview.cs` | 预览面板 |

### 修改

| 文件 | 改动 |
|---|---|
| `Plugin/Models/NameplateProfile.cs` | 追加 7 个字段 + `Migrate()` |
| `Plugin/Services/ColorHelper.cs` | `BuildStyledName` 改为转调 `EffectRenderer.Build`（保留签名，避免破坏调用点）；保留 Hex 转换工具 |
| `Plugin/Services/NameplateService.cs` | ① 用 `EffectRenderer`；② `TryGetNamePlateScreenCenter` 改用 `ScreenX/ScreenY`；③ 粒子改为 `ParticleSystem`；④ 去掉 `EnableFancyFx && FlowMode > 0` 的耦合 |
| `Plugin/Windows/ConfigWindow.cs` | 重构「名称与颜色」页；新增特效下拉、色盘、粒子下拉、预览 |
| `Plugin/Plugin.cs` | `OnDraw()` 开头加 `EffectClock.Sample()`；加载配置后调 `MyProfile.Migrate()` |
| `Plugin/NameplateSync.csproj` | 版本 → `1.1.0.0` |

### 不要动

- `SyncClient.cs`（协议不变，只是 Profile 多几个可选字段）
- `StickerManager.cs`
- `Server/`

---

## 12. 兼容性

1. **旧配置**：`FlowMode` / `StartColorHex` / `EndColorHex` / `GlowColorHex` 全部保留字段。`Migrate()` 只在新字段缺失（`EffectId == -1`）时执行一次。
2. **旧客户端**：新版 Profile 多出的字段，旧客户端反序列化时会忽略（`System.Text.Json` / `Newtownsoft` 默认行为），不会崩。
3. **服务器**：`SyncClient` 只要把整个 Profile 序列化就行，无需改协议。
4. **JSON 体积**：`CustomPaletteHexes` 最多 8 个节点 × 约 12 字符 = 96 字符，可接受。
5. **远端旧 Profile**：从服务器反序列化出来的 `EffectId` 可能是 `-1`（旧客户端上传的），
   **不能**直接 `(TextEffect)p.EffectId` 强转。在 `EffectRenderer.Build` 入口和 `SyncClient`
   收到 Profile 后各做一次 `if (p.EffectId < 0) p.Migrate();`（双保险）。

### 12.1 现有代码的已知 bug（本次必须顺手修）

**`ColorHelper.RgbToRgbaUInt` 的字节序写反了。**

```csharp
// 现状 —— 错的
return (r << 24) | (g << 16) | (b << 8) | 0xFFu;   // 0xRRGGBBAA
```

Lumina 的 `PushColorRgba(uint)` / `PushEdgeColorRgba(uint)` 要的是 **`0xAABBGGRR`**（小端 ABGR）。
按现在这样传进去，红色通道被当成 alpha、绿蓝互换 —— 结果是**颜色整体错乱**，
而且 **alpha 由红色分量决定**：名字偏红的玩家会变成半透明甚至发黑，偏蓝的反而全不透明。
这不只是难看，是会让人以为「颜色设置不生效」。

修法（二选一，推荐第一种）：

```csharp
// 方案 A：直接用四参重载，根本不碰 uint 字节序
lb.PushColorRgba(r, g, b, 255);
lb.PushEdgeColorRgba(er, eg, eb, 255);

// 方案 B：保留 uint，但修正打包顺序
static uint ToAbgr(Vector3 rgb) =>
    ((uint)0xFF << 24) | ((uint)(rgb.Z * 255) << 16) | ((uint)(rgb.Y * 255) << 8) | (uint)(rgb.X * 255);
```

`PaletteUtil.ToRgba`（§6.2）已经是正确的 `0xAABBGGRR`，只要**全工程统一走它**，
不要再用旧的 `RgbToRgbaUInt`。

---

## 13. 性能约束

| 项 | 上限 |
|---|---|
| 同屏名牌 | 100（游戏上限） |
| SeString 重建频率 | 动画玩家 ≤ 60Hz；静态玩家 **0 次**（命中静态缓存） |
| 粒子总数 | ≤ 192 |
| `EffectRenderer` 每秒分配 | 目标 < 200KB/s |
| 20 人同屏帧率损失 | < 5% |

必须做的：

- 每字符颜色数组：`n <= 96` 用 `stackalloc`，超过走 `ArrayPool<int>`（见 §7 的 `Build`）。
- 缓存只 `Clear()` 不重建；`AnimatedCache` 每 120 帧清一次。
- 粒子用 `stackalloc` 或固定数组池，不要 LINQ。

---

## 14. 验收清单

功能：

- [ ] 10 种字体特效可切换，切换后 1 帧内生效
- [ ] 预览区与游戏内名牌**颜色一致、相位一致**
- [ ] 色盘取色，拖动即预览，松开即写入配置
- [ ] 色节点可增删（≤8），可一键彩虹 / 两色 / 重置
- [ ] 9 种粒子可切换，数量 4~24、大小 0.5~2.0、速度可调
- [ ] 粒子与字体特效**独立开关**（可以只开粒子不开流光）
- [ ] 旧配置升级后不丢颜色、不崩

缺陷修复：

- [ ] **站着不动盯名牌 30 秒，流光一直在走**（§3.0 的 `RequestRedraw` 验收，这是「中断」的主因）
- [ ] 连续观察 30 分钟，流光无跳格（§3.1 精度 + §3.5 插值的验收）
- [ ] 观察不到速度归零的「顿点」（§3.2 sin 往返）
- [ ] 2 字短名字也有明显流动（§3.3 按长度归一化）
- [ ] 转动视角时相邻名牌流动同步（§3.4 每帧多次采样）
- [ ] 贴纸在 UI 缩放 100%/150%/200% 下都贴合名字
- [ ] **窗口模式且窗口不在 (0,0) 时贴纸不偏移**（验证没有双倍 `vp.Pos`）
- [ ] 名牌被游戏隐藏时**不出现悬空贴纸**
- [ ] 颜色通道正确：`#FF0000` 的描边显示为红色（验证字节序，见 §12.1）
- [ ] emoji 名字（如 `🌸珊瑚`）不被替换成 `�`

回归：

- [ ] 贴纸功能、云同步、配置保存不受影响
- [ ] `dotnet build -c Release` 0 warning 0 error
- [ ] 旧包（1.0.0.8）配置能被新版本读取，且 `EffectId == -1` 自动迁移
- [ ] 色节点位置拖动后**重启游戏仍保留**（验证 §10.3 的 `@percent` 持久化）

---

## 15. 分阶段交付（建议）

| 阶段 | 内容 | 可独立验证 |
|---|---|---|
| **P1** | `EffectClock` + `RequestRedraw` 泵（§3.0）+ `Palette` + `EffectRenderer` + 6 种特效 + 修坐标 + 修字节序（§12.1） | 流光不中断、颜色正确 |
| **P2** | 预览面板 + 色盘 UI + 色节点编辑 | 所见即所得 |
| **P3** | `ParticleSystem` + 9 种粒子 | 粒子独立可选 |
| **P4** | 缓存与性能优化、旧配置迁移、验收 | 帧率达标 |

每阶段单独发版（`1.1.0.x`），不要憋一次大版本 —— 上一个 1.0.0.8 就是因为编译失败整包没发出去。

---

## 16. 参考：Honorific 的关键实现

- 仓库：<https://github.com/Caraxi/Honorific>
- 取色（整数步进，**必须照抄这个思路**）：

```csharp
private static readonly Stopwatch TimeSinceStart = Stopwatch.StartNew();

public static RGB GetColourRGB(GradientStyle style, int chrIndex, int throttle, bool animate = true)
{
    var rainbowColors = style.Colours;
    var animationOffset = animate ? TimeSinceStart.ElapsedMilliseconds / 15 : 0;
    var m = style.AnimationStyle == GradientAnimationStyle.Pulse ? 0 : 1;
    var i = (animationOffset / throttle + (chrIndex * m)) % rainbowColors.GetLength(0);
    return new(rainbowColors[i, 0], rainbowColors[i, 1], rainbowColors[i, 2]);
}
```

- 动画只有三种：`Pulse`（整段同步）、`Wave`（字符偏移）、`Static`（不动）。
- 渲染只做两件事：`PushColorRgba`（主色）+ `PushEdgeColorRgba`（渐变描边）。
- 预览用 `ImGuiHelpers.SeStringWrapped`，与正式渲染共用同一个 `ToSeString()`。

---

## 17. 提交要求

- 分支：`feat/nameplate-fx-v2`
- 每个阶段一个 PR，标题带阶段号
- 提交前必须：`powershell -NoProfile -ExecutionPolicy Bypass -File .\verify-release.ps1 -Local` 通过
- 版本号只改 `Plugin/NameplateSync.csproj` 一处，**不要手动改 `docs/pluginmaster.json`**（workflow 会自动同步）

---

## 18. 审阅修订记录（v2.1）

本版已按 Antigravity 的事实性审核报告逐条修正。该报告结论为 `approved=false`、
`riskLevel=high`、7 条 `issues` + 2 条 `suggestions`，
依据是反编译本地 `Dalamud.dll` / `Lumina.dll` / `FFXIVClientStructs.dll` / `Dalamud.Bindings.ImGui.dll`（API 15）。
原始报告见 bridge 的 job 输出：`jobs/review-20261210161707-830fe1/review.md`。

| # | 审核发现 | 严重度 | 处理位置 |
|---|---|---|---|
| 1 | `OnNamePlateUpdate` 仅在 `(UpdateFlags & 1) != 0` 时触发，静止时流光停帧；全程没调 `RequestRedraw()` | high | **新增 §3.0** |
| 2 | 50ms 缓存与 15ms 步进互相破坏；`ticks * speed` 仍丢精度；把毫秒当秒乘 | high | 重写 §3.5（连续相位+插值）、§7.1（统一秒）、§7.3（分层缓存） |
| 3 | `WorldToScreen` 内部已含 `vp.Pos`，会双倍偏移；宽度漏乘 `addon->Scale`；用 `&&` 漏判单轴越界 | high | 重写 §4 |
| 4 | `ImDrawListPtr.AddEllipseFilled` 在 API 15 中不存在 | high | §8.2 改用 `AddConvexPolyFilled` |
| 5 | `foreach (var c in text)` 遍历的是 `char`，会拆坏 emoji 代理对 | medium | §7.2 改 `EnumerateRunes()` + `Append(Rune)` |
| 6 | 缓存 key 未含文本；远端 `EffectId == -1` 未迁移就强转 | medium | §7.3、§12 第 5 条、§7 入口兜底 |
| 7 | 位置滑块与「不存位置」矛盾；`stackalloc` 无阈值；`EffectPreview.Draw` 返回类型与注释不符；ULP 数值偏差 | low | §10.3 改存 `@percent`、§7 加 96 阈值、§9.2 改 `SeStringDrawResult`、§3.1 修正 |
| S1 | 建议用四参 `PushColorRgba` 绕开字节序；旧 `RgbToRgbaUInt` 字节序是反的 | — | **新增 §12.1** |
| S2 | `SeStringDrawParams` 默认 `Edge = false`，预览需显式打开 | — | §9.1 加 `Edge = true` |

> 两点提醒：
> - 第 1 条直接改写了「中断」的主因判断 —— 它是**事件不触发**，不是动画精度不够。
> - 第 3 条与 §12.1 的字节序问题是**现有 1.0.0.8 就存在的真实 bug**，与特效无关，建议在 P1 一起修掉。
