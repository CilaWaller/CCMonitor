# CCMonitor v4 视觉原型 —— 自包含打包脚本
# 产物：dist\CCMonitor.V4\（可直接双击运行，不依赖本机 .NET / WindowsAppSDK 运行时）
#       dist\CCMonitor.V4-win-x64.zip（分发用压缩包）
param(
    [string]$Configuration = "Release",
    [switch]$SkipZip
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
# Keep the standalone publish path independent of permissions on the system MSBuildTemp directory.
$env:TMP = $env:TEMP = (New-Item -ItemType Directory -Path (Join-Path $root 'build\publish-temp') -Force).FullName
$env:MSBUILDDISABLENODEREUSE = '1'
$candidates = @(
    $(if ($env:DOTNET_ROOT) { Join-Path $env:DOTNET_ROOT "dotnet.exe" }),
    (Join-Path $root "..\..\tools\dotnet\dotnet.exe"),
    "dotnet"
)
$dotnet = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $dotnet) { $dotnet = "dotnet" }
$env:DOTNET_ROOT = Split-Path -Parent (Get-Command $dotnet).Source
if (Test-Path -LiteralPath (Join-Path $env:DOTNET_ROOT "dotnet.exe")) {
    $env:DOTNET_MULTILEVEL_LOOKUP = "0"
    if ($env:PATH -notlike "$env:DOTNET_ROOT;*") { $env:PATH = "$env:DOTNET_ROOT;" + $env:PATH }
}

$out = Join-Path $root "dist\CCMonitor.V4"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

# 依赖未变时跳过还原：本机 NuGet 缓存有 ACL 问题，外网不稳时 restore 会卡十几分钟
#
# 但有一个致命陷阱：assets 是否包含 runtimepack（自包含运行时）是在「还原」时
# 由 SelfContained 的值决定的。csproj 里写死 <SelfContained>false</SelfContained>，
# 所以默认 restore 产出的 assets 是「依赖框架」形态；publish 哪怕带上
# --self-contained true，只要 --no-restore 复用这份 assets，产物就没有运行时，
# 启动报 "You must install or update .NET / No frameworks were found"。
#
# 因此：assets 存在时用 --no-restore 跳过还原，但必须显式把 SelfContained 作为
# 属性传给 publish（-p:SelfContained=true），让它压过 csproj 里的 false。
$assets = Join-Path $root "obj\project.assets.json"
$hasRuntimePack = $false
if (Test-Path $assets) {
    # 注意：assets 里 runtimepack 的写法在不同 SDK/包版本下不一致（有的写
    # runtimepack.Microsoft.NETCore.App.Runtime，有的只是包名），按字符串
    # 匹配会误判成「缺 runtimepack」进而触发一次几十分钟的联网还原。
    # 实测用 --no-restore 直接 publish 能产出完整自包含包，所以这里不再
    # 预先还原：先 --no-restore 发布，真失败了再还原重试一次。
    $raw = Get-Content $assets -Raw
    $hasRuntimePack = $raw -match 'runtimepack|Microsoft\.NETCore\.App\.Runtime'
}
if (-not $hasRuntimePack) {
    Write-Host "警告：assets 里没看到 runtimepack 字样，仍先尝试 --no-restore 发布"
}
$noRestore = @("--no-restore")
$makePri = "C:\Program Files (x86)\Windows Kits\10\bin\x64\makepri.exe"
$priArgs = @()
if (Test-Path -LiteralPath $makePri) { $priArgs = @("-p:MakePriExeFullPath=$makePri") }

Write-Host "publish -> $out"
& $dotnet publish (Join-Path $root "CCMonitor.V4.Prototype.csproj") `
    -c $Configuration `
    -r win-x64 `
    -p:SelfContained=true `
    --self-contained true `
    -p:WindowsAppSDKSelfContained=true `
    -p:PublishSingleFile=false `
    -p:PublishReadyToRun=false `
    -p:EnableCompressionInSingleFile=false `
    -o $out @noRestore @priArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }
& (Join-Path $root 'tools\Merge-WinUIResources.ps1') -Configuration $Configuration -MakePri $makePri

# 自包含核验：runtimeconfig 必须是 includedFrameworks（自包含），
# 若仍是 framework（依赖框架式）则说明运行时没打进去，直接失败，
# 绝不把一个不能独立启动的包交给安装器。
$rcPath = Join-Path $out "CCMonitor.V4.Prototype.runtimeconfig.json"
if (-not (Test-Path $rcPath)) { throw "发布产物缺少 runtimeconfig.json" }
$rc = Get-Content $rcPath -Raw
if ($rc -match '"includedFrameworks"') {
    Write-Host "自包含校验通过（includedFrameworks）"
} elseif ($rc -match '"framework"') {
    throw "发布产物是依赖框架式（缺运行时），启动会报 'No frameworks were found'。请检查 restore 是否带 -p:SelfContained=true"
}

# 不把本机试跑日志打进分发产物
Remove-Item (Join-Path $out "startup.log") -Force -ErrorAction SilentlyContinue

# Windows App SDK 1.8 自包含发布默认带上 Windows ML 运行时（onnxruntime + DirectML +
# NpuDetect，约 39 MB）。本应用不做本地推理，整块裁掉；裁后发布包启动/采集自检通过。
$mlPayload = @(
    'onnxruntime.dll',
    'DirectML.dll',
    'Microsoft.ML.OnnxRuntime.dll',
    'onnxruntime_providers_shared.dll',
    'NpuDetect'
)
foreach ($item in $mlPayload) {
    $path = Join-Path $out $item
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

# 4.6.28 体积瘦身（A 组）：发布后清掉「装了但从不加载」的载荷。
# 全部实测过：删完副本启动正常、7 个页面预热全部实例化成功、无 XamlParseException。
# 五块来源：
#   1) .NET 调试/诊断组件（mscordaccore / mscordbi / DiaSymReader / createdump），
#      只有调试器和崩溃转储用，发布包不需要 —— 6.1 MB；
#   2) WindowsAppSDK 元包连带进来的 AI / ML / Widgets / WebView2 投影，
#      本应用没有本地推理、没有 widget、没有 WebView —— 8.8 MB；
#   3) 46 个 .winmd：只给 XAML 编译器做元数据，运行时不用；
#   4) Microsoft.UI.Xaml.Phone.dll 及 89 个用不到的语言目录（只留 zh-CN / zh-TW / en-us，
#      应用只支持中英双语）—— 5.5 MB；
#   5) pdb、试跑日志等杂项。
# 注意：docs\provider-plugin-spec.md 必须保留 —— 设置页「插件规范」按钮要打开它。
$noiseFiles = @(
    'mscordaccore.dll', 'mscordbi.dll', 'Microsoft.DiaSymReader.Native.amd64.dll',
    'createdump.exe', 'WebView2Loader.dll', 'System.Numerics.Tensors.dll',
    'Microsoft.UI.Xaml.Phone.dll', 'startup.log', 'uacprobe.txt'
)
foreach ($name in $noiseFiles) {
    $path = Join-Path $out $name
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}
# 带版本号后缀的 mscordaccore_amd64_amd64_8.0.xxxx.dll
Get-ChildItem $out -File | Where-Object { $_.Name -like 'mscordaccore_*' } | Remove-Item -Force
# AI / ML / Widgets / WebView2 整族
Get-ChildItem $out -File | Where-Object {
    $_.Name -like 'Microsoft.Windows.AI*' -or
    $_.Name -like 'Microsoft.Windows.Widgets*' -or
    $_.Name -like 'Microsoft.Web.WebView2*'
} | Remove-Item -Force
# WinRT 元数据与符号
Get-ChildItem $out -File -Filter *.winmd | Remove-Item -Force
Get-ChildItem $out -File -Filter *.pdb | Remove-Item -Force
Get-ChildItem $out -File -Filter *.log | Remove-Item -Force
# 语言目录：应用只有 zh-CN / en-US 两套文案，WinUI 自身资源留中英 + 繁体即可。
# 语言标签可包含任意多个子标签（如 sr-Cyrl-RS、ca-Es-VALENCIA）。
# 明确保留包内内容目录，并打印候选项，避免误删 Assets/docs/Plugins 等非语言目录。
$keepDirectories = @('zh-CN', 'zh-TW', 'en-us', 'Assets', 'docs', 'Plugins', 'Microsoft.UI.Xaml')
$languageDirectories = @(Get-ChildItem $out -Directory | Where-Object {
    $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)*$' -and $_.Name -notin $keepDirectories
})
if ($languageDirectories.Count -gt 0) {
    Write-Host ("删除多余语言目录: " + (($languageDirectories | ForEach-Object { $_.Name }) -join ', '))
    $languageDirectories | Remove-Item -Recurse -Force
}
# Microsoft.UI.Xaml.Phone.dll 已删，保留下来的语言目录里它的 .mui 资源也一并删掉。
Get-ChildItem $out -Recurse -File -Filter 'Microsoft.UI.Xaml.Phone.dll.mui' | Remove-Item -Force

# OUI 前缀表（1.2 MB 文本）压缩成 Brotli 再随包分发，运行时按需解压到内存；
# 文本 1.22 MB → 约 0.35 MB。
$ouiCsv = Join-Path $out "Assets\oui.csv"
if (Test-Path -LiteralPath $ouiCsv) {
    $ouiBr = Join-Path $out "Assets\oui.csv.br"
    # PowerShell 5.1（.NET Framework）没有 BrotliStream，改用 common 下的 ouipack。
    $ouipack = 'E:\test\common\ouipack\bin\Release\net8.0\ouipack.exe'
    & $ouipack $ouiCsv $ouiBr
    if ($LASTEXITCODE) { throw "oui brotli failed: $LASTEXITCODE" }
    Remove-Item -LiteralPath $ouiCsv -Force
    Write-Host "oui: $([math]::Round((Get-Item $ouiBr).Length / 1KB, 0)) KB (brotli)"
}

$exe = Join-Path $out "CCMonitor.V4.Prototype.exe"
if (-not (Test-Path $exe)) { throw "missing exe: $exe" }
if (-not (Test-Path (Join-Path $out "ccm_core.dll"))) { throw "missing ccm_core.dll in package" }

# 系统屏保随包分发（安装包会把它放进 %LOCALAPPDATA%\CCMonitor\Saver）
$scr = Join-Path (Split-Path $root -Parent) "scr\out\CCMonitor.scr"
if (Test-Path $scr) {
    Copy-Item -LiteralPath $scr -Destination (Join-Path $out "CCMonitor.scr") -Force
    Write-Host "scr: $scr"
} else {
    Write-Host "WARN: 未找到 $scr，安装包将缺少系统屏保"
}

& "$root\..\plugins\package.ps1" -Destination $out
$sizeMb = [math]::Round(((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host "package size: $sizeMb MB"

Copy-Item "$root/LICENSE","$root/THIRD-PARTY-NOTICES.txt" -Destination $out
if (-not $SkipZip) {
    $zip = Join-Path $root "dist\CCMonitor.V4-win-x64.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip -CompressionLevel Optimal
    Write-Host "zip: $zip"
}
