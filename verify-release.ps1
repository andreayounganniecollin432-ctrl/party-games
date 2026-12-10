<#
    verify-release.ps1 —— 发版体检：确认「清单里写的版本」和「包里实际的版本」完全一致。

    Dalamud 更新插件时会做一次硬校验：
        zip 内 <InternalName>.json 的 AssemblyVersion  ==  pluginmaster.json 的 AssemblyVersion
    只要不相等，玩家那边就会看到：
        System.Exception: Distributed plugin version does not match repo version,
        distributed: x.y.z.a repo: x.y.z.b

    最常见的翻车方式是：版本号改了、清单也提交了，但打包那一步失败了 /
    忘了传 zip —— pluginmaster 指向新版本，zip 还是旧的。

    本脚本逐条比对 pluginmaster 里的每个插件：
        1) 清单版本
        2) DownloadLink 实际下载到的 zip 内 <InternalName>.json 的版本
    不一致就红字报错并以退出码 1 结束，可以直接串进发版流程。

    用法：
        .\verify-release.ps1                     # 查 docs/pluginmaster.json 里所有条目（线上 URL）
        .\verify-release.ps1 -Local              # 查本地 docs/ 下的文件，不联网
        .\verify-release.ps1 -File docs\pluginmaster.json
        .\verify-release.ps1 -Only NameplateSync # 只查一个插件
        .\verify-release.ps1 -Fix               # 把清单版本回退成包里真实的版本（应急解锁）
#>
param(
    [string]$File = 'docs\pluginmaster.json',
    [switch]$Local,
    [string]$Only,
    [switch]$Fix
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$utf8 = New-Object System.Text.UTF8Encoding($false)
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-RemoteText([string]$url) {
    $ProgressPreference = 'SilentlyContinue'
    $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 120
    if ($r.Content -is [byte[]]) { return $utf8.GetString($r.Content) }
    return [string]$r.Content
}

# ---------------------------------------------------------------- 读清单

$masterPath = if ([System.IO.Path]::IsPathRooted($File)) { $File } else { Join-Path $root $File }
if (-not (Test-Path $masterPath)) { throw "找不到清单：$masterPath" }

$masterText = [System.IO.File]::ReadAllText($masterPath, [System.Text.Encoding]::UTF8)
$master = $masterText | ConvertFrom-Json

Write-Host ""
Write-Host "清单：$masterPath"
Write-Host ("共 {0} 个插件；模式：{1}" -f $master.Count, $(if ($Local) { '本地' } else { '线上' }))
Write-Host ""

$problems = @()
$rows = @()

foreach ($p in $master) {
    if ($Only -and $p.InternalName -ne $Only) { continue }

    $declared = $p.AssemblyVersion
    $real = $null
    $note = ''
    $fail = $false

    $link = $p.DownloadLinkInstall
    $zipText = $null

    if ($Local) {
        # 本地模式：从清单里的 DownloadLink 反推 docs/ 下的文件名
        $leaf = [System.IO.Path]::GetFileName(([uri]$link).AbsolutePath)
        $zipPath = Join-Path (Split-Path $masterPath) $leaf
        if (-not (Test-Path $zipPath)) { $fail = $true; $note = "本地缺包：$leaf" }
        else { $zipText = 'local:' + $zipPath }
    } else {
        $zipText = $link
    }

    if (-not $fail) {
        try {
            if ($Local) {
                $zipPath = $zipText.Substring(6)
                $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
            } else {
                $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("verify-{0}-{1}.zip" -f $p.InternalName, [guid]::NewGuid().ToString('N'))
                $ProgressPreference = 'SilentlyContinue'
                Invoke-WebRequest -Uri $zipText -OutFile $tmp -UseBasicParsing -TimeoutSec 300
                $archive = [System.IO.Compression.ZipFile]::OpenRead($tmp)
            }

            try {
                $entries = $archive.Entries | Where-Object {
                    $_.FullName -match ('(^|/)' + [regex]::Escape($p.InternalName) + '\.json$')
                }
                if (-not $entries) {
                    $fail = $true
                    $note = "包里找不到 $($p.InternalName).json"
                } else {
                    $e = $entries[0]
                    $sr = New-Object System.IO.StreamReader($e.Open(), [System.Text.Encoding]::UTF8)
                    try { $inner = $sr.ReadToEnd() | ConvertFrom-Json } finally { $sr.Close() }
                    $real = $inner.AssemblyVersion
                    if (-not $real) { $fail = $true; $note = '包内清单没有 AssemblyVersion' }
                }
            } finally { $archive.Dispose() }
            if (-not $Local -and $tmp -and (Test-Path $tmp)) { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
        } catch {
            $fail = $true
            $note = "下载/读取失败：$($_.Exception.Message)"
        }
    }

    $ok = (-not $fail) -and ($real -eq $declared)
    $rows += [pscustomobject]@{
        Plugin    = $p.InternalName
        Declared  = $declared
        InPackage = $(if ($real) { $real } else { '—' })
        Result    = $(if ($ok) { 'OK' } elseif ($fail) { 'ERROR' } else { 'MISMATCH' })
        Note      = $note
    }

    if (-not $ok) {
        $problems += [pscustomobject]@{ InternalName = $p.InternalName; Declared = $declared; Real = $real; Note = $note }
    }
}

$rows | Format-Table -AutoSize

# ---------------------------------------------------------------- 结论

if ($problems.Count -eq 0) {
    Write-Host "全部一致，可以放心让玩家更新。" -ForegroundColor Green
    exit 0
}

Write-Host ""
Write-Host "发现 $($problems.Count) 个版本不一致，玩家点「更新」会报：" -ForegroundColor Red
Write-Host "    Distributed plugin version does not match repo version" -ForegroundColor DarkGray
Write-Host ""
foreach ($x in $problems) {
    $d = if ($x.Declared) { $x.Declared } else { '—' }
    $r = if ($x.Real) { $x.Real } else { '—' }
    Write-Host ("  {0}: 清单写 {1}，包里是 {2}  {3}" -f $x.InternalName, $d, $r, $x.Note) -ForegroundColor Yellow
}

if ($Fix) {
    Write-Host ""
    Write-Host "正在把清单版本回退成包里的真实版本（应急解锁，之后记得补发正确的包）..." -ForegroundColor Cyan
    $text = $masterText
    foreach ($x in $problems) {
        if (-not $x.Real) { continue }
        # 只替换属于该插件那一段里的版本号：用 InternalName 定位起止
        $start = $text.IndexOf('"InternalName": "' + $x.InternalName + '"')
        if ($start -lt 0) { continue }
        $end = $text.IndexOf(']', $start)
        if ($end -lt 0) { $end = $text.Length }
        $seg = $text.Substring($start, $end - $start)
        $seg2 = [regex]::Replace($seg, '"AssemblyVersion": "[^"]*"', '"AssemblyVersion": "' + $x.Real + '"')
        $seg2 = [regex]::Replace($seg2, '"TestingAssemblyVersion": "[^"]*"', '"TestingAssemblyVersion": "' + $x.Real + '"')
        $text = $text.Substring(0, $start) + $seg2 + $text.Substring($end)
    }
    [System.IO.File]::WriteAllText($masterPath, $text, $utf8)
    Write-Host "已写回 $masterPath（提交并推送后生效）。" -ForegroundColor Green
    Write-Host "建议接着跑 .\verify-release.ps1 复查一次。" -ForegroundColor Gray
}

exit 1
