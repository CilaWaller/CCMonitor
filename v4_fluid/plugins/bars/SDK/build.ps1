param([string]$Dotnet="dotnet.exe")
$ErrorActionPreference="Stop"
$root=(Resolve-Path "$PSScriptRoot\..\..\..").Path
$dir=New-Item -ItemType Directory -Force "$PSScriptRoot\..\violet"
$base=Split-Path (Get-Command $Dotnet).Source
$csc=(Get-ChildItem "$base\sdk\8.*\Roslyn\bincore\csc.dll" | Select-Object -Last 1).FullName
$ref=Get-ChildItem "$base\packs\Microsoft.NETCore.App.Ref\8.*\ref\net8.0\*.dll" | ForEach-Object { '/r:'+$_.FullName }
& $Dotnet $csc /nologo /target:library /optimize+ @ref "/r:$root\CCMonitor.V4.Prototype.dll" "/out:$dir\bar.dll" "$PSScriptRoot\Example.cs"
if($LASTEXITCODE){throw "Compiler failed"}
'{"Id":"violet","Name":"Violet","Version":1,"Width":138,"Gap":5}' | Set-Content "$dir\plugin.json" -Encoding utf8
