# 构建 CCMonitor V4 安装包（Inno Setup 6，单中文界面）
# 前置：dist\CCMonitor.V4\ 已由 pack.ps1 生成，且已清理非中文语言资源
#
# 版本号来自 v4_fluid\VERSION.txt（唯一来源）；.iss 里也是 FileRead 同一个文件，
# 这里只读出用于打印产物路径，不再各自硬编码。

$ErrorActionPreference = "Stop"
$compiler = Join-Path $PSScriptRoot '..\..\..\tools\mingw64\bin\gcc.exe'
if (!(Test-Path $compiler)) { $compiler = (Get-Command gcc).Source }
& $compiler -municode -O2 -s "$PSScriptRoot\close-old.c" -o "$PSScriptRoot\close-old.exe"
if ($LASTEXITCODE) { throw 'close-old build failed' }

$root = $PSScriptRoot
$prototype = Split-Path $root -Parent
$dist = Join-Path $prototype "dist\CCMonitor.V4"

$versionFile = Join-Path (Split-Path $prototype -Parent) "VERSION.txt"
if (-not (Test-Path $versionFile)) { throw "缺少 $versionFile" }
$version = (Get-Content $versionFile -Raw).Trim()
if (-not $version) { throw "VERSION.txt 为空" }
Write-Host "version: $version"

if (-not (Test-Path $dist)) { throw "缺少 dist\CCMonitor.V4，请先运行 pack.ps1" }
if (-not (Test-Path (Join-Path $dist "CCMonitor.V4.Prototype.exe"))) { throw "缺少主程序 exe" }
if (-not (Test-Path (Join-Path $dist "CCMonitor.scr"))) { throw "缺少 CCMonitor.scr，请从 v4_fluid\scr\out 复制" }

$isccCandidates = @(
    (Join-Path $prototype "..\..\tools\inno\ISCC.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "未找到 ISCC.exe（请安装 Inno Setup 6）" }

# 语言文件需放在编译器 Languages 目录
$langDir = Join-Path (Split-Path $iscc -Parent) "Languages"
if (-not (Test-Path $langDir)) { New-Item -ItemType Directory -Path $langDir -Force | Out-Null }
$isl = Join-Path $prototype "build\ChineseSimplified.isl"
if (Test-Path $isl) {
    Copy-Item $isl (Join-Path $langDir "ChineseSimplified.isl") -Force
}
if (-not (Test-Path (Join-Path $langDir "ChineseSimplified.isl"))) { throw "缺少 ChineseSimplified.isl（应在 prototype\build\ 下）" }

Write-Host "ISCC: $iscc"
& $iscc (Join-Path $root "CCMonitor.V4.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed: $LASTEXITCODE" }

$out = Join-Path $prototype "dist\CCMonitor-Setup-$version.exe"
if (-not (Test-Path $out)) { throw "ISCC 成功但未生成 $out" }

# ---- 把 requireAdministrator 写进 Setup.exe 的清单 ----
#
# Inno Setup 6.7 的 SetupLdr 自带清单是 asInvoker，提权靠装载器运行时再拉起自己。
# 两个后果：exe 没有 UAC 盾牌；装载器要先解压到 %TEMP%\is-*.tmp，普通权限下
# 一旦 Temp ACL 有问题就报「错误 5: 拒绝访问」直接退出，根本走不到提权。
# 改成 requireAdministrator 后，Windows 在进程创建时就弹 UAC。
$manifestTool = Join-Path (Split-Path $prototype -Parent) "tools\set-manifest.exe"
if (-not (Test-Path $manifestTool)) {
    # 首次构建时编译这个工具（需要 mingw 的 gcc 在 PATH 里）
    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    if ($gcc) {
        $srcTool = Join-Path (Split-Path $prototype -Parent) "tools\set-manifest.c"
        if (Test-Path $srcTool) {
            & $gcc.Source -O2 -municode -o $manifestTool $srcTool
            if ($LASTEXITCODE -ne 0) { throw "编译 set-manifest.exe 失败: $LASTEXITCODE" }
        }
    }
}
if (Test-Path $manifestTool) {
    & $manifestTool $out requireAdministrator
    if ($LASTEXITCODE -ne 0) { throw "写入 requireAdministrator 清单失败: $LASTEXITCODE" }
} else {
    Write-Host "警告: 未找到 set-manifest.exe，安装包清单仍是 asInvoker（不会显示 UAC 盾牌）"
}

Get-Item $out | Select-Object FullName, Length, LastWriteTime
