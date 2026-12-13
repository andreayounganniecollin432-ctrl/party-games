# 好友雷达 · FriendScope

FFXIV Dalamud 插件：**自动刷新好友列表，一眼看到好友此刻在哪个服务器。**

游戏原生好友列表的「当前服务器」只有手动点刷新才会更新，好友悄悄跨服过去了你还以为他在原来那个服。
这个插件在独立窗口里替你定时向服务器请求刷新，并且把结果按服务器分组显示出来。

![status](https://img.shields.io/badge/Dalamud-API%2015-blue)

## 功能

- **独立页面**：`/fscope`（或 `/friendlist`）打开，不占用游戏原生好友列表
- **自动刷新**：窗口打开时按间隔（默认 60 秒，可调 20~300 秒）自动请求，等于替你按刷新按钮
- **当前服务器一览**：绿色 = 和你同服，橙色 = 在其它服，灰色 = 离线
- **换服高亮**：好友换服后显示 `旧服 → 新服` 和 `NEW`，保留 3 分钟
- **换服提醒**：可选，好友换服时在聊天栏提示（`好友 珊瑚 从「红玉海」换到了「摩杜纳」`）
- **在线分布**：窗口顶部直接列出「哪个服上有几个好友在线」
- **搜索 / 排序 / 只看在线**：按名字、服务器、区域、部队模糊搜索
- **右键菜单**：复制角色名、`名字@服务器`、`/tell`、`/invite` 命令
- **最近变动记录**：窗口右上角「变动 N」按钮，查看本次登录以来所有换服记录
- 本地缓存最后已知服务器：离线好友或这次没拿到数据时，显示「上次已知」而不是空白

## 安装

本插件发布在作者自己的 Dalamud 插件仓库：

```
https://andreayounganniecollin432-ctrl.github.io/party-games/pluginmaster.json
```

游戏内 `/xlplugins` → 设置 → 插件仓库 → 添加上面的地址 → 搜索「好友雷达」→ 安装。

开发版手动安装：把 `FriendScope.dll`、`FriendScope.json`、`FriendScope.deps.json`
放进 `%APPDATA%\XIVLauncher\devPlugins\FriendScope\`，游戏内 `/xldev` 加载。

## 使用

| 命令 | 作用 |
|---|---|
| `/fscope` | 打开 / 聚焦好友雷达窗口 |
| `/friendlist` | 同上（别名） |

窗口顶部：

- **立即刷新**：手动请求一次服务器
- **自动刷新** + 间隔滑条：窗口打开时按间隔自动请求
- **关窗口也刷新**：关掉窗口仍然后台定时刷新（默认关，省请求）
- **只看在线 / 显示离线 / 换服提醒**：顾名思义
- **排序**：按服务器 / 按在线 / 按名字 / 按最近变动
- **搜索框**：名字、服务器、区域、部队都能搜

> 刷新是向游戏服务器发真实的好友列表请求。请把间隔保持在 20 秒以上，
> 官方接口对频繁刷新可能限流。默认 60 秒足够用。

## 原理

游戏把好友列表放在 `InfoProxyFriendList`（`FFXIVClientStructs`）里，每个条目
`CharacterData` 带 `HomeWorld` / `CurrentWorld` / `Location` / `Job` / 在线状态位。
游戏原生 UI 的刷新按钮最终调用 `InfoProxyFriendList.RequestData()` 向服务器请求最新数据。

本插件做两件事：

1. 定时调用 `RequestData()`（按配置的间隔），然后把回包后的内存数据读出来；
2. 把 `CurrentWorld` 和上一次读取的值对比，检测到变化就记录并（可选）发聊天提醒。

全程只读游戏内存 + 调用游戏自己的刷新函数，不改游戏数据、不注入额外封包。

## 已知限制

- 服务器刷新有频率限制，记得别把间隔调太小。
- 离线好友的「当前服务器」可能是最后一次在线时的位置；插件会标注「上次已知」。
- 好友列表数据依赖游戏客户端本身，刚登录的几秒内可能还是空的。
- 只在国服 / 国际服的标准客户端上测试过思路，UI 细节需要实机验收。

## 构建

需要 .NET 10 SDK 和 Dalamud 库（`DalamudLibPath` 指向解压后的 dalamud-distrib）：

```powershell
dotnet build FriendScope/FriendScope.csproj -c Release -p:DalamudLibPath="C:\path\to\dalamud-distrib\"
```

产物：`FriendScope/bin/Release/FriendScope/latest.zip`（可直接放进 devPlugins）。

## 许可

MIT
