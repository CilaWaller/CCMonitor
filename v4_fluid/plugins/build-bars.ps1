param([Parameter(Mandatory)][string]$Destination,[Parameter(Mandatory)][string]$HostDll)
$ErrorActionPreference='Stop'
$dotnet=Join-Path $PSScriptRoot '..\..\tools\dotnet'
$ref=Get-ChildItem "$dotnet\packs\Microsoft.NETCore.App.Ref\8.*\ref\net8.0\*.dll" | ForEach-Object { '/r:'+$_.FullName }
$csc=(Get-ChildItem "$dotnet\sdk\8.*\Roslyn\bincore\csc.dll" | Select-Object -Last 1).FullName
foreach($id in 'tile-dot','glass','prism','luna','tide'){
    $opt=@{'tile-dot'='DOTS';glass='MICRO';prism='LENS';luna='MOON';tide='WAVE'}[$id]
    $src=if($id -eq 'tile-dot'){'Dots.cs'}else{'Gauge.cs'}
    $dir=(New-Item -ItemType Directory -Force "$Destination\bars\$id").FullName
    & "$dotnet\dotnet.exe" $csc /nologo /target:library /optimize+ /define:$opt @ref "/r:$HostDll" "/out:$dir\bar.dll" "$PSScriptRoot\bars\$src"
    if($LASTEXITCODE){throw "bar plugin $id failed"}
    Copy-Item "$PSScriptRoot\bars\$id\plugin.json" $dir -Force
}
