# build-themes.ps1 — 把八套内置主题编进同一个 CCMonitor.scr（4.4.0 起）
#
#   .\build-themes.ps1                       # 全八主题 -> ..\out\CCMonitor.scr
#   .\build-themes.ps1 -Themes editorial     # 只链 editorial（作者独立验证用）
#   .\build-themes.ps1 -Themes axis,bento    # 任意子集
#
# 共享骨架：saver_host.c + canvas.c + theme_registry.c（三者归共享层，主题作者不得改）。
# 每个主题只贡献 style_<id>.c，导出唯一符号 ccm_style_<id>。
# _gen\theme_link.c 按本次链接的主题生成，因此别人的半成品不会拖垮你的构建。

param(
    [string[]]$Themes = @('editorial', 'bento', 'axis', 'poster', 'prism', 'luna', 'tide', 'dusk'),
    [string]$Scr = '',
    [switch]$NoBackup,
    [switch]$Verbose
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$scrRoot = Split-Path -Parent $here          # ...\v4_fluid\scr
$repo = Split-Path -Parent (Split-Path -Parent $scrRoot)

$gcc = Join-Path $repo 'tools\mingw64\bin\gcc.exe'
if (-not (Test-Path -LiteralPath $gcc)) { throw "gcc not found: $gcc" }

# 本机 %TEMP% 有 ACL 问题（gcc 建临时文件会 Permission denied），固定到本次构建目录下（见下）

$meta = [ordered]@{
    editorial = @{ file = 'style_editorial.c'; name = '晨刊' }
    bento     = @{ file = 'style_bento.c';     name = '四窗'   }
    axis      = @{ file = 'style_axis.c';      name = '霓虹节拍' }
    poster    = @{ file = 'style_poster.c';    name = '满幅海报' }
    prism     = @{ file = 'style_prism.c';     name = '水墨山岚' }
    luna      = @{ file = 'style_luna.c';      name = '月相' }
    dusk      = @{ file = 'style_dusk.c';     name = '暮湾' }
    tide      = @{ file = 'style_tide.c';      name = '潮汐' }
}

if (-not $Scr) { $Scr = Join-Path $scrRoot 'out\CCMonitor.scr' }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Scr) | Out-Null

# ---- 旧产物留档（只做一次，回滚就靠它）----
$legacyDir = Join-Path $scrRoot 'out\legacy'
$legacy = Join-Path $legacyDir 'CCMonitor-4.3.5-gdi.scr'
if (-not $NoBackup -and (Test-Path -LiteralPath $Scr) -and -not (Test-Path -LiteralPath $legacy)) {
    New-Item -ItemType Directory -Force -Path $legacyDir | Out-Null
    Copy-Item -LiteralPath $Scr -Destination $legacy -Force
    Write-Host ("  backup legacy -> {0}" -f $legacy)
}

# ---- 选定主题校验 + 生成 theme_link.c ----
$selected = @()
foreach ($t in $Themes) {
    $id = $t.Trim().ToLower()
    if (-not $meta.Contains($id)) { throw "未知主题 '$t'（可选：$($meta.Keys -join ', ')）" }
    $file = Join-Path $here $meta[$id].file
    if (-not (Test-Path -LiteralPath $file)) { throw "缺少主题源文件: $file" }
    $selected += $id
}
if ($selected.Count -eq 0) { throw '至少需要一个主题' }

$genDir = Join-Path (Split-Path -Parent $Scr) '_gen'
New-Item -ItemType Directory -Force -Path $genDir | Out-Null
$tmp = Join-Path $genDir 'tmp'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$env:TMP = $tmp; $env:TEMP = $tmp; $env:TMPDIR = $tmp
$out=Split-Path -Parent $Scr
$lib=@('-ld2d1','-ldwrite','-lole32','-luuid','-lgdi32','-luser32','-lshell32')
$flags=@('-O2','-s','-DNDEBUG','-Wall','-Wextra','-I',$here)
$canvas=Join-Path $genDir 'canvas.o'
& $gcc @flags -c "$here\canvas.c" -o $canvas
if($LASTEXITCODE){throw 'canvas failed'}
foreach($id in $selected){
    $dir=New-Item -ItemType Directory -Force -Path "$out\Plugins\savers\$id"
    $entry=Join-Path $genDir "$id.c"
    @"
#include "style_api.h"
extern const saver_style ccm_style_$id;
__declspec(dllexport) const saver_style *ccm_saver_v1(unsigned state,unsigned style){
    return state==sizeof(saver_state) && style==sizeof(saver_style) ? &ccm_style_$id : NULL;
}
"@ | Set-Content $entry -Encoding utf8
    & $gcc @flags -shared $entry "$here\style_$id.c" $canvas -o "$dir\saver.dll" @lib
    if($LASTEXITCODE){throw "plugin $id failed"}
    Copy-Item "$scrRoot\..\prototype\Assets\SaverThemes\$id.png" "$dir\preview.png" -Force
    @{Id=$id;Name=$meta[$id].name;Engine=$id;Version=1} | ConvertTo-Json | Set-Content "$dir\plugin.json" -Encoding utf8
}
$gccArgs=$flags+@('-municode','-mwindows','-DCCM_MULTI_THEME','-o',$Scr,"$here\saver_host.c",$canvas,"$here\theme_registry.c")+$lib
if ($Verbose) { Write-Host ($gcc + ' ' + ($gccArgs -join ' ')) }
& $gcc @gccArgs
if ($LASTEXITCODE -ne 0) { throw "gcc failed with $LASTEXITCODE" }

# ---- ccm_core.dll 就位（/dump 与实跑都从 .scr 同目录加载）----
$scrOutDir = Split-Path -Parent $Scr
$core = Join-Path $scrOutDir 'ccm_core.dll'
if (-not (Test-Path -LiteralPath $core)) {
    $sources = @(
        (Join-Path $scrRoot 'out\ccm_core.dll'),
        (Join-Path $env:LOCALAPPDATA 'CCMonitor\Saver\ccm_core.dll')
    )
    $copied = $false
    foreach ($s in $sources) {
        if ((Test-Path -LiteralPath $s) -and ($s -ne $core)) {
            Copy-Item -LiteralPath $s -Destination $core -Force; $copied = $true; break
        }
    }
    if (-not $copied) { Write-Host '  warn: ccm_core.dll 缺失，配额数据将不可用' -ForegroundColor Yellow }
}

$item = Get-Item -LiteralPath $Scr
$hash = (Get-FileHash -LiteralPath $Scr -Algorithm SHA256).Hash.Substring(0, 16)
Write-Host ("  {0}  {1:N0} B  sha256:{2}" -f $item.Name, $item.Length, $hash) -ForegroundColor Green
Write-Host ("  independent DLLs: {0}" -f ($selected -join ', '))
