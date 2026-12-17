param([Parameter(Mandatory)][string]$Destination,[Parameter(Mandatory)][string]$HostDll)
$ErrorActionPreference='Stop'
$dotnet=Join-Path $PSScriptRoot '..\..\tools\dotnet'
$ref=Get-ChildItem "$dotnet\packs\Microsoft.NETCore.App.Ref\8.*\ref\net8.0\*.dll" | ForEach-Object { '/r:'+$_.FullName }
$csc=(Get-ChildItem "$dotnet\sdk\8.*\Roslyn\bincore\csc.dll" | Select-Object -Last 1).FullName
$cc="$PSScriptRoot\providers\commandcode"
& "$dotnet\dotnet.exe" $csc /nologo /nullable:enable /target:library /optimize+ @ref "/r:$HostDll" "/resource:$cc\Request.json,Request.json" "/out:$Destination\commandcode\adapter.dll" "$cc\Adapter.cs" "$cc\Reset.cs"
if($LASTEXITCODE){throw 'CommandCode build failed'}
& "$dotnet\dotnet.exe" $csc /nologo /nullable:enable /target:library /optimize+ @ref "/r:$HostDll" "/out:$Destination\codex\probe.dll" "$PSScriptRoot\providers\codex\AccountProbe.cs"
if($LASTEXITCODE){throw 'Codex probe build failed'}
& "$dotnet\dotnet.exe" $csc /nologo /nullable:enable /target:library /optimize+ @ref "/r:$HostDll" "/out:$Destination\antigravity\adapter.dll" "$PSScriptRoot\providers\antigravity\AntigravityQuota.cs" "$PSScriptRoot\providers\antigravity\Adapter.cs"
if($LASTEXITCODE){throw 'Antigravity adapter build failed'}
