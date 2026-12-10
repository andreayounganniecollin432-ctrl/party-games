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

### 3.1 根因 A（主因）：`Environment.TickCount64` 转 float，精度随开机时间劣化

`ColorHelper.BuildStyledName()` 第 94 行：

```csharp
float timePhase = (float)((Environment.TickCount64 / 1000.0) * Math.Clamp(flowSpeed, 0.1f, 5.0f));
```

`TickCount64` 是**开机以来的毫秒数**，会一直变大。`float` 只有 24 位尾数：

| 开机时长 | 秒数 | float 在该量级的精度 | 后果 |
|---|---|---|---|
| 1 小时 | 3.6e3 | ~0.0005 s | 正常 |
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

### 3.5 修复方案（照抄 Honorific 的整数步进）

新增 `Plugin/Effects/EffectClock.cs`：

```csharp
using System.Diagnostics;

namespace NameplateSync.Effects;

/// <summary>
/// 全局特效时钟。整数毫秒步进，永不因为运行时间长而丢精度。
/// 每帧只采样一次，同帧内所有名牌共享同一相位。
/// </summary>
public static class EffectClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();

    /// <summary>帧号，用于判断本帧是否已采样。</summary>
    public static long Frame { get; private set; }

    /// <summary>当前毫秒（自插件加载起）。</summary>
    public static long ElapsedMs { get; private set; }

    /// <summary>在 Plugin.OnDraw / OnNamePlateUpdate 入口调用一次。</summary>
    public static void Sample() => ElapsedMs = Watch.ElapsedMilliseconds;

    /// <summary>
    /// 色带索引。整数运算 + 取模，天然循环无缝，不存在溢出/精度问题。
    /// </summary>
    /// <param name="paletteLength">色带长度（>=2）</param>
    /// <param name="speed">速度倍率（0.1 ~ 5.0）</param>
    /// <param name="charOffset">字符偏移（Wave 模式传字符下标，Pulse 传 0）</param>
    /// <param name="msPerStep">每格毫秒数，默认 15（约 66 格/秒）</param>
    public static int PaletteIndex(int paletteLength, float speed, int charOffset = 0, int msPerStep = 15)
    {
        if (paletteLength < 2) paletteLength = 2;
        if (msPerStep < 1) msPerStep = 1;

        long ticks = ElapsedMs / msPerStep;          // 整数格
        long advance = (long)(ticks * speed);         // 倍率放大，仍是 long
        long i = (advance + charOffset) % paletteLength;
        if (i < 0) i += paletteLength;
        return (int)i;
    }
}
```

调用约定：

- `Plugin.OnDraw()` 开头 `EffectClock.Sample();`（每帧一次）
- `NameplateService.OnNamePlateUpdate` 里**不要**再采样，直接用 `EffectClock.ElapsedMs`
- 任何地方禁止再出现 `Environment.TickCount64` / `DateTime.Now` 作为动画时间源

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
var nameText = npObj.NameText;
if (nameText != null && nameText->AtkResNode.IsVisible())
{
    float nx = nameText->AtkResNode.ScreenX;
    float ny = nameText->AtkResNode.ScreenY;
    float nw = nameText->AtkResNode.Width  * nameText->AtkResNode.ScaleX;
    float nh = nameText->AtkResNode.Height * nameText->AtkResNode.ScaleY;

    // ScreenX/Y 是左上角，转成中心
    center    = new Vector2(nx + nw * 0.5f, ny + nh * 0.5f);
    halfWidth = Math.Max(16f, nw * 0.5f);
    return true;
}
```

`AtkComponentNode` 兜底分支同样改用 `root->AtkResNode.ScreenX/ScreenY`。

保留 `OverlayOffsetX/Y` 作为用户的**微调**手段，但默认值应改成 `0`。

> **健壮性兜底（必须实现）**：`ScreenX/ScreenY` 在节点被隐藏、刚出现、或被 UI 钳制时可能是 `0` 或陈旧值。
>
> 为此把方法签名改成带上角色对象（现有实现只有 `entityId`，拿不到世界坐标）：
> ```csharp
> private unsafe bool TryGetNamePlateScreenCenter(
>     IPlayerCharacter pc, out Vector2 center, out float halfWidth)
> {
>     // ...前面按 entityId 找到 npObj 的分支...
>
>     // 明显无效 → 回退到世界坐标投影
>     if ((nx <= 0f && ny <= 0f) ||
>         nx > ImGui.GetIO().DisplaySize.X * 2 || ny > ImGui.GetIO().DisplaySize.Y * 2)
>     {
>         var head = pc.Position + new Vector3(0f, 1.55f, 0f);
>         if (!gameGui.WorldToScreen(head, out var proj)) return false;
>         center = proj;
>         halfWidth = Math.Clamp(48f, 16f, 200f);
>         return true;
>     }
>
>     // ...正常返回真实坐标...
> }
> ```
> 调用点相应改成 `TryGetNamePlateScreenCenter(pc, out var npCenter, out var realHalfW)`。
>
> **验收时必须实测三种情况**：① UI 缩放 100/150/200%；② 名牌位于屏幕边缘（被钳制）；
> ③ 刚进入视野的玩家（节点刚出现）。三种都对才算修好。
>
> 如果实测发现 `ScreenX` 在某些 UI 缩放下整体偏移一个固定量，再补一个按 `addon->Scale` 的校正系数，
> **不要**用 `OverlayOffsetX/Y` 去补（那是给用户微调用的）。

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
public static class EffectRenderer
{
    /// <summary>主入口：生成带颜色的 SeString。每帧调用。</summary>
    public static SeString Build(string text, NameplateProfile p, Palette palette)
    {
        if (string.IsNullOrEmpty(text)) return SeString.Empty;

        var effect = (TextEffect)p.EffectId;
        if (effect == TextEffect.Static || text.Length == 1)
            return BuildFlat(text, palette, p);

        // 预计算每个字符的主色/描边色，再一次性构建 SeString
        Span<uint> fg   = stackalloc uint[text.Length];
        Span<uint> edge = stackalloc uint[text.Length];
        Compute(effect, text.Length, p, palette, fg, edge);
        return Emit(text, fg, edge);
    }
}
```

### 7.1 取色表（每种特效的算法）

设 `N = palette.Length`，`t = EffectClock.ElapsedMs`，`speed = clamp(p.FlowSpeed, 0.1f, 5f)`。

| 特效 | 主色索引 | 描边索引 | 备注 |
|---|---|---|---|
| `Static` | `0` | `0` 调暗 | 全段同色 |
| `Gradient` | `⌊i / len * N⌋` | 主色调暗 | 静态 |
| `GradientWave` | `PaletteIndex(N, speed, i)` | `PaletteIndex(N, speed*0.6f, i) ` 调暗 | **Honorific Wave** |
| `GradientPulse` | `PaletteIndex(N, speed, 0)` | 同索引调暗 | **Honorific Pulse**，整段同步 |
| `Rainbow` | `HsvToRgb((i/len*2 - t*0.18*speed) mod 1)` | 主色调暗 | 独立色相，不依赖色带 |
| `Aurora` | `PaletteIndex(N, speed, i)` 再乘 `0.75+0.25*sin(t*0.8+i*0.5)` | 主色调暗 | 波浪 + 亮度呼吸 |
| `Neon` | 色带第 0 格提饱和到 1.0 | 主色 × 1.4 提亮 | 主色饱和、描边更亮 |
| `Fire` | 色带 `(N - 1 - ((t/20 + i*3) % N))` | 主色调暗 | 反向流动（向上） |
| `Ice` | `PaletteIndex(N, speed*0.4f, i)` | 白偏冷 | 低频闪烁：`alpha = 0.85 + 0.15*sin(t*2+i)` |
| `Fade` | `PaletteIndex(N, speed, 0)` | 主色调暗 | 整段呼吸明暗 |

「主色调暗」= `Vector3 * 0.45f`，与现状 `edgeRgb = Lerp(baseGlow, fg*0.45f, 0.4f)` 保持一致。

### 7.2 输出 SeString

```csharp
private static SeString Emit(string text, ReadOnlySpan<uint> fg, ReadOnlySpan<uint> edge)
{
    var lb = new Lumina.Text.SeStringBuilder();
    int i = 0;
    foreach (var c in text)          // 注意：用 rune 遍历，别用 text[i] 拆代理对
    {
        lb.PushColorRgba(fg[i]);
        lb.PushEdgeColorRgba(edge[i]);
        lb.AppendChar(c);
        lb.PopEdgeColor();
        lb.PopColor();
        i++;
    }
    return SeString.Parse(lb.GetViewAsSpan());
}
```

> 现有代码 `lb.Append(text[i].ToString())` 对代理对（emoji）会拆坏，顺手修掉。

### 7.3 缓存

`Emit` 每帧为每个玩家分配一个 SeString。20 人同屏 × 60fps = 1200 次/秒，必须做缓存：

```csharp
// key = (播放器 key, 颜色指纹)，值 = SeString
// 颜色指纹 = EffectId + Palette.Hash + FlowSpeed + (t / 50ms)  // 20Hz 刷新，肉眼够
private static readonly Dictionary<(ulong, ulong), SeString> Cache = new();
```

**关键**：缓存 key 里带时间片（`t / 50`），同一 50ms 内多个玩家/多次调用复用同一个 SeString，把 1200 次/秒降到约 60 次/秒。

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
| `Petals` | 下落 + `x += sin(t*2+seed)*6` + 旋转 | `AddEllipseFilled` 或两个三角拼成花瓣，rotation 随时间 |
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
    });
```

要点：

- **必须用和名牌完全相同的 `EffectRenderer.Build()` 产出**，否则预览和实际不一致（这是 Honorific 容易犯的错）。
- 预览每帧重算（颜色在变），但可以复用 50ms 缓存。
- 预览区放在窗口顶部固定位置，横跨整行，背景画一个深色圆角底（方便看浅色特效）。
- 再画一行「贴纸 + 粒子」的预览：用 `drawList.AddImage` 和 `ParticleSystem.Draw` 画在预览文字两侧。

### 9.2 预览控件 `Plugin/Windows/EffectPreview.cs`

```csharp
public static class EffectPreview
{
    /// <summary>在当前位置画一块预览面板。返回本帧是否被点击。</summary>
    public static void Draw(NameplateProfile profile, Palette palette, string sampleText);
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

`CustomPaletteHexes` 存 `string[]`，每项 `#RRGGBB`，按位置排序但**不存位置**（按数组顺序等分），简化同步体积：

```csharp
var stops = p.CustomPaletteHexes?
    .Select((hex, i) => new ColourStop(i / (float)Math.Max(1, len - 1), ColorHelper.HexToVector3(hex)))
    .ToArray();
```

> 若将来需要精确位置，再升级成 `"#RRGGBB@50"` 格式。**本期不要做**，避免同步协议复杂化。

---

## 11. 文件改动清单

### 新增

| 文件 | 内容 |
|---|---|
| `Plugin/Effects/EffectClock.cs` | 全局时钟 + `PaletteIndex` |
| `Plugin/Effects/Palette.cs` | 色带数据结构 + `ColourStop` |
| `Plugin/Effects/PaletteUtil.cs` | 色带构建 / HSV 插值 / 转 RGBA |
| `Plugin/Effects/PalettePresets.cs` | 10~14 套预设色带 |
| `Plugin/Effects/TextEffect.cs` | 特效枚举 |
| `Plugin/Effects/EffectRenderer.cs` | **核心**：特效 → SeString，含 50ms 缓存 |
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
4. **JSON 体积**：`CustomPaletteHexes` 最多 8×7=56 字符，可接受。

---

## 13. 性能约束

| 项 | 上限 |
|---|---|
| 同屏名牌 | 100（游戏上限） |
| SeString 重建频率 | ≤ 20Hz/玩家（靠 50ms 缓存） |
| 粒子总数 | ≤ 192 |
| `EffectRenderer` 每秒分配 | 目标 < 200KB/s |
| 20 人同屏帧率损失 | < 5% |

必须做的：

- `stackalloc` 复用于每字符颜色数组（长度 ≤ 64，超过才 new）。
- `Dictionary` 缓存用 `Clear()` 而不是重建（每 5 秒清一次旧 key）。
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

- [ ] **连续观察 30 分钟，流光无跳格、无中断**（根因 A 的验收；与 §3.5 保持一致）
- [ ] 观察不到速度归零的「顿点」（根因 B）
- [ ] 2 字短名字也有明显流动（根因 C）
- [ ] 转动视角时相邻名牌流动同步（根因 D）
- [ ] 贴纸在 UI 缩放 100%/150%/200% 下都贴合名字（缺陷 #2）
- [ ] 贴纸不再随视角漂移

回归：

- [ ] 贴纸功能、云同步、配置保存不受影响
- [ ] `dotnet build -c Release` 0 warning 0 error
- [ ] 旧包（1.0.0.8）配置能被新版本读取

---

## 15. 分阶段交付（建议）

| 阶段 | 内容 | 可独立验证 |
|---|---|---|
| **P1** | `EffectClock` + `Palette` + `EffectRenderer` + 6 种特效 + 修坐标 | 流光不中断、颜色正确 |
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
