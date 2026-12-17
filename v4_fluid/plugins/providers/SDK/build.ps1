param([string]$Dotnet="dotnet.exe")
$ErrorActionPreference="Stop"
$root=(Resolve-Path "$PSScriptRoot\..\..\..").Path
$base=Split-Path (Get-Command $Dotnet).Source
$csc=(Get-ChildItem "$base\sdk\8.*\Roslyn\bincore\csc.dll" | Select-Object -Last 1).FullName
if(!$csc){throw 'Install .NET 8 SDK first'}
$ref=Get-ChildItem "$base\packs\Microsoft.NETCore.App.Ref\8.*\ref\net8.0\*.dll" | ForEach-Object { '/r:'+$_.FullName }
$dir=New-Item -ItemType Directory -Force "$PSScriptRoot\..\sessiondemo"
& $Dotnet $csc /nologo /target:library /nullable:enable /optimize+ @ref "/r:$root\CCMonitor.V4.Prototype.dll" "/out:$dir\adapter.dll" "$PSScriptRoot\Demo.cs"
if($LASTEXITCODE){throw "Compiler failed"}
Copy-Item "$PSScriptRoot\sessiondemo.json" "$dir\provider.json" -Force
