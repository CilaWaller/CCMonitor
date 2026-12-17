# build-all.ps1 — 一键构建（换机后从这里开始）
#
#   .\build-all.ps1                递增 PATCH 版本 → 编译 → 自包含 dist → 安装包
#   .\build-all.ps1 -NoBump       不递增版本，仅重建（重跑/复现）
#   .\build-all.ps1 -Bump minor   按 MINOR 递增
#   .\build-all.ps1 -SkipZip      不生成 win-x64.zip（省 1 分钟）
#   .\build-all.ps1 -SkipInstaller 只到 dist，不编译安装包
#   .\build-all.ps1 -Quick        只编译原型（快速验证代码能过，不递增版本）
#
# 依赖全部在本目录 tools\ 内：dotnet\（.NET 8 SDK）、mingw64\（C 编译器）、inno\（ISCC）。
# 首次构建需要联网还原 NuGet 包（约 1 GB），之后走本机缓存。
#
# 版本号唯一来源：v4_fluid\VERSION.txt
#   csproj 通过 MSBuild 读它注入 Version/FileVersion/InformationalVersion
#   installer\CCMonitor.V4.iss 通过 FileRead 读它注入 AppVersion 与输出文件名
#   本脚本只负责「递增 + 写回」，其余位置一律不得硬编码版本号。

param(
    [ValidateSet('patch', 'minor', 'major', 'none')]
    [string]$Bump = 'patch',
    [switch]$NoBump,
    [switch]$SkipZip,
    [switch]$SkipInstaller,
    [switch]$Quick
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$tools = Join-Path $root 'tools'

if (-not (Test-Path (Join-Path $tools 'dotnet\dotnet.exe'))) { throw "缺少 tools\dotnet\dotnet.exe" }
$env:DOTNET_ROOT = Join-Path $tools 'dotnet'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
if ($env:PATH -notlike "*$env:DOTNET_ROOT*") { $env:PATH = "$env:DOTNET_ROOT;" + $env:PATH }
$env:PATH = (Join-Path $tools 'mingw64\bin') + ';' + $env:PATH

# MSBuild 的 Exec 任务会在 %TEMP%\MSBuildTemp 下写临时 .cmd。
# 这个目录在本机会间歇性报 UnauthorizedAccessException（残留句柄/ACL 抖动），
# 因此把构建临时目录固定到仓库内，并在每次构建前清空。
$buildTemp = Join-Path $root '.build-tmp'
if (Test-Path $buildTemp) {
    Get-ChildItem $buildTemp -Force -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item $_.FullName -Recurse -Force -ErrorAction Stop } catch { }
    }
} else {
    New-Item -ItemType Directory -Path $buildTemp -Force | Out-Null
}
$env:TMP = $buildTemp
$env:TEMP = $buildTemp
$env:MSBUILDDISABLENODEREUSE = '1'

$prototype = Join-Path $root 'v4_fluid\prototype'
$csproj = Join-Path $prototype 'CCMonitor.V4.Prototype.csproj'
$versionFile = Join-Path $root 'v4_fluid\VERSION.txt'

# ---- NuGet：优先复用已有还原结果 ----
# 本机 %LOCALAPPDATA%\.nuget 有 ACL 问题，外网不稳时 restore 会卡十几分钟。
# obj\project.assets.json 存在且依赖未变时，用 --no-restore 直接跳过还原。
# 若要改依赖，先设环境变量 NUGET_PACKAGES 指向可写目录再手动 restore 一次。
$assets = Join-Path $prototype 'obj\project.assets.json'
$noRestore = @()
if (Test-Path $assets) {
    $noRestore = @('--no-restore')
} else {
    Write-Host "警告：缺少 project.assets.json，将执行 NuGet 还原（需要可用的包源）" -ForegroundColor Yellow
}

# ---- 0. 版本递增（Quick 模式不动版本号） ----
if ($Quick -or $NoBump) { $Bump = 'none' }

if (-not (Test-Path $versionFile)) { throw "缺少 $versionFile" }
$current = (Get-Content $versionFile -Raw).Trim()
if ($current -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
    throw "VERSION.txt 格式非法: '$current'（应为 MAJOR.MINOR.PATCH）"
}
$major = [int]$Matches[1]; $minor = [int]$Matches[2]; $patch = [int]$Matches[3]

if ($Bump -eq 'none') {
    $version = $current
    Write-Host "== 0/4 版本 $version（未递增） =="
} else {
    switch ($Bump) {
        'major' { $major++; $minor = 0; $patch = 0 }
        'minor' { $minor++; $patch = 0 }
        'patch' { $patch++ }
    }
    $version = "$major.$minor.$patch"
    # 无 BOM 纯 ASCII + 末尾换行
    [System.IO.File]::WriteAllText($versionFile, "$version`n", (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "== 0/4 版本 $current -> $version ==" -ForegroundColor Cyan
}

# 只结束正在占用构建产物的实例。已安装的 CCMonitor 可以继续运行。
$outputPrefixes = @('bin', 'dist') | ForEach-Object { (Join-Path $prototype $_) + [IO.Path]::DirectorySeparatorChar }
foreach ($process in (Get-Process -Name 'CCMonitor.V4.Prototype' -ErrorAction SilentlyContinue)) {
    $processPath = $process.Path
    if (-not $processPath) { continue }
    foreach ($prefix in $outputPrefixes) {
        if (-not $processPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
        try {
            $process.Kill()
            if (-not $process.WaitForExit(3000)) { throw "进程未及时退出" }
        } catch { Write-Host "  warn: 无法结束占用产物的进程 pid $($process.Id)：$_" }
        break
    }
}

Write-Host "== 1/4 原型 Release 构建 =="
# 本机 Defender/策略会拒绝 offline SDK 里的 makepri.exe（0x80070005），
# 但 Windows Kits 的同一版本 makepri 可正常写 PRI；显式覆盖，避免构建卡死。
$makePri = "C:\Program Files (x86)\Windows Kits\10\bin\x64\makepri.exe"
$priArgs = @()
if (Test-Path -LiteralPath $makePri) { $priArgs = @("-p:MakePriExeFullPath=$makePri") }
# 干净快照：先构建 core_dll 并放到 csproj 期望的位置（原仓库依赖历史产物）。
& (Join-Path $root 'v4_fluid\plugins\build-native.ps1')
if ($LASTEXITCODE -ne 0) { throw "native build failed: $LASTEXITCODE" }
$coreDst = Join-Path $root 'v4_fluid\core_dll\build'
New-Item -ItemType Directory -Force $coreDst | Out-Null
Copy-Item (Join-Path $prototype 'build\native413\ccm_core.dll') (Join-Path $coreDst 'ccm_core.dll') -Force

& "$env:DOTNET_ROOT\dotnet.exe" build $csproj -c Release @noRestore @priArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed: $LASTEXITCODE" }

if ($Quick) {
    Write-Host "== Quick 模式：只构建原型，结束 =="
    exit 0
}

Write-Host "== 2/4 屏保（原生 scr，单文件内置多套主题） =="
# 4.4.0 起第 2 步走 scr\styles 的多主题链路（由 build-themes.ps1 将默认主题编进同一个
# CCMonitor.scr）。旧的 GDI 单版式构建 v4_fluid\scr\build.ps1 仍然保留可单独运行，
# 其产物被本步覆盖前已留档在 scr\out\legacy\CCMonitor-4.3.5-gdi.scr。
& (Join-Path $root 'v4_fluid\scr\styles\build-themes.ps1')
if ($LASTEXITCODE -ne 0) { throw "saver build failed: $LASTEXITCODE" }
$builtScr = Join-Path $root 'v4_fluid\scr\out\CCMonitor.scr'
if (-not (Test-Path -LiteralPath $builtScr)) { throw "missing $builtScr" }
"   scr: {0:N0} B" -f (Get-Item $builtScr).Length

Write-Host "== 3/4 自包含打包 =="
if ($SkipZip) {
    & (Join-Path $prototype 'pack.ps1') -SkipZip
} else {
    & (Join-Path $prototype 'pack.ps1')
}

if (-not $SkipInstaller) {
    Write-Host "== 4/4 安装包 =="
    & (Join-Path $prototype 'installer\build-installer.ps1')
}

Write-Host ''
Write-Host "产物（版本 $version）："
Get-ChildItem (Join-Path $prototype 'dist') -Force | ForEach-Object {
    if ($_.PSIsContainer) {
        $mb = [math]::Round(((Get-ChildItem $_.FullName -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
        "  {0,-34} {1,8} MB (目录)" -f $_.Name, $mb
    } else {
        "  {0,-34} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)
    }
}
