# Merge WinUI resources from this publish, even if the SDK generated an empty pri.resfiles on clean builds.
param([string]$Configuration = 'Release',
      [string]$MakePri = 'C:\Program Files (x86)\Windows Kits\10\bin\x64\makepri.exe')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$ridPath = "$Configuration\net8.0-windows10.0.19041.0\win-x64"
$obj = Join-Path $root "obj\$ridPath"
$out = Join-Path $root 'dist\CCMonitor.V4'
$name = 'CCMonitor.V4.Prototype'
if (!(Test-Path -LiteralPath $MakePri)) {
    $MakePri = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makepri.exe' |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (!$MakePri) { $MakePri = (Get-Command makepri.exe -ErrorAction Stop).Source }
}
$stage = (New-Item -Path (Join-Path $obj 'publish-resources') -ItemType Directory -Force).FullName
$priFiles = foreach ($file in 'Microsoft.UI.pri','Microsoft.UI.Xaml.Controls.pri','Microsoft.WindowsAppRuntime.pri') {
    (Get-Item -LiteralPath (Join-Path $out $file) -ErrorAction Stop).FullName
}
$list = Join-Path $stage 'publish.resfiles'
[IO.File]::WriteAllLines($list,[string[]]$priFiles,[Text.UTF8Encoding]::new($false))
[xml]$config = Get-Content -LiteralPath (Join-Path $obj 'priconfig.xml') -Raw
$index = @($config.resources.index | Where-Object { $_.startIndexAt -like '*\pri.resfiles' })
if ($index.Count -ne 1) { throw 'Expected one PRI index in priconfig.xml' }
$index[0].SetAttribute('startIndexAt', $list.Substring($root.Length + 1))
$cf = Join-Path $stage 'publish.xml'
$config.Save($cf)
$embed = Join-Path $obj 'embed'
foreach ($xbf in Get-Content -LiteralPath (Join-Path $embed 'embed.resfiles')) {
    if (!$xbf) { continue }
    $dest = Join-Path $embed $xbf
    [IO.Directory]::CreateDirectory((Split-Path -Parent $dest)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $root "bin\$ridPath\$xbf") -Destination $dest -Force
}
$pri = Join-Path $stage "$name.pri"
& $MakePri new /pr $root /cf $cf /of $pri /in $name /o
if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $pri).Length -le (Get-Item -LiteralPath $priFiles[1]).Length) {
    throw 'Published PRI is missing embedded WinUI resources'
}
Copy-Item -LiteralPath $pri -Destination $out -Force
Write-Host "WinUI resources merged ($((Get-Item -LiteralPath $pri).Length) bytes)"
