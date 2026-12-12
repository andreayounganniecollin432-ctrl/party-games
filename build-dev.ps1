<#
    本地开发构建：编译当前分支，产出一个可以直接丢进 devPlugins 的目录。

    用途：开发期测试（尤其是 D3D 渲染层这类高风险改动），
    不推送、不发版、不影响线上玩家。

    用法：
        .\build-dev.ps1                          # 编当前分支，输出到 output\NameplateSync-dev
        .\build-dev.ps1 -SkipBuild               # 复用上次编译结果，只重新收集文件
        .\build-dev.ps1 -OutDir D:\test\nps      # 自定义输出目录

    测试步骤：
        1. 运行本脚本，得到 OutDir（默认 C:\Coral\output\NameplateSync-dev）
        2. 把整个目录拷到游戏机器的：
           %APPDATA%\XIVLauncher\devPlugins\NameplateSync\
        3. 重启游戏，Dalamud 插件列表里会出现带「dev」标记的 NameplateSync
        4. 正式版和 dev 版可以同时存在，测试时把正式版禁用即可
#>
param(
    [string]$OutDir = 'C:\Coral\output\NameplateSync-dev',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

$root = 'C:\Coral\dalamud-party-games'
$csproj = Join-Path $root 'Plugin\NameplateSync.csproj'
$bin = Join-Path $root 'Plugin\bin\Release'

function Write-Step($msg) { Write-Host "[dev] $msg" -ForegroundColor Cyan }

# ---------------------------------------------------------------- 当前分支

$git = 'C:\Coral\tools\PortableGit\bin\git.exe'
if (-not (Test-Path $git)) { $git = 'git' }
$branch = (& $git -C $root rev-parse --abbrev-ref HEAD 2>&1 | Out-String).Trim()
$sha = (& $git -C $root rev-parse --short HEAD 2>&1 | Out-String).Trim()
Write-Step "分支 $branch @ $sha"

# ---------------------------------------------------------------- 编译

if (-not $SkipBuild) {
    $dotnet = @(
        "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe",
        "$env:ProgramFiles\dotnet\dotnet.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if (-not $dotnet) {
        $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($cmd) { $dotnet = $cmd.Source } else { throw '找不到 dotnet' }
    }

    $lib = 'C:\Coral\dalamud-party-games\_dl\dalamud-distrib\extracted'
    if (-not (Test-Path (Join-Path $lib 'Dalamud.dll'))) {
        throw "找不到 Dalamud 程序集：$lib"
    }

    Write-Step '编译中…'
    & $dotnet build $csproj -c Release "-p:DalamudLibPath=$($lib.TrimEnd('\') + '\')"
    if ($LASTEXITCODE -ne 0) { throw "编译失败（exit $LASTEXITCODE）" }
}

# ---------------------------------------------------------------- 收集

if (-not (Test-Path $bin)) { throw "没有编译产物：$bin" }

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Get-ChildItem $OutDir -File -Force | Remove-Item -Force

# devPlugins 只需要这三个；贴纸和铭牌底板都是 EmbeddedResource，已经在 dll 里
$required = @('NameplateSync.dll', 'NameplateSync.json', 'NameplateSync.deps.json')
foreach ($name in $required) {
    $src = Join-Path $bin $name
    if (-not (Test-Path $src)) { throw "编译产物缺 $name" }
    Copy-Item $src $OutDir -Force
}

# ---------------------------------------------------------------- 版本信息

$ver = 'unknown'
try {
    [xml]$xml = [System.IO.File]::ReadAllText($csproj, [System.Text.Encoding]::UTF8)
    $ver = $xml.Project.PropertyGroup.Version
} catch {}

$readme = @(
    "NameplateSync 本地测试版",
    "",
    "版本:   $ver",
    "分支:   $branch",
    "提交:   $sha",
    "构建:   $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')",
    "",
    "用法：",
    "  1. 把本目录整体拷到游戏机器的",
    "     %APPDATA%\XIVLauncher\devPlugins\NameplateSync\",
    "  2. 重启游戏",
    "  3. Dalamud 插件列表里选带 dev 标记的 NameplateSync",
    "  4. 测试期间建议先禁用正式版，避免两个同时加载",
    "",
    "这是本地构建，不会推送、不影响线上玩家。"
) -join "`r`n"
[System.IO.File]::WriteAllText((Join-Path $OutDir 'README.txt'), $readme, (New-Object System.Text.UTF8Encoding($false)))

$dll = Get-Item (Join-Path $OutDir 'NameplateSync.dll')
Write-Step "完成：$OutDir"
Write-Step ("dll {0:N0} bytes / 版本 {1} / 分支 {2}" -f $dll.Length, $ver, $branch)
Write-Host ''
Write-Host '把上面这个目录整体拷到游戏机器的 devPlugins\NameplateSync\ 即可测试。' -ForegroundColor Green
