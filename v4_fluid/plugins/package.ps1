param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$dest=Join-Path $Destination 'Plugins'
$native=(Resolve-Path "$PSScriptRoot\..\prototype\build\native413").Path
Copy-Item "$native\ccm_core.dll" $Destination -Force
& "$PSScriptRoot\build-bars.ps1" -Destination $dest -HostDll "$Destination\CCMonitor.V4.Prototype.dll"
foreach($id in 'editorial','bento','prism','luna','axis','dusk','tide','poster'){
    $dir=New-Item -ItemType Directory -Force "$dest\savers\$id"
    foreach($file in 'plugin.json','preview.png','saver.dll'){
        Copy-Item "$PSScriptRoot\..\scr\out\Plugins\savers\$id\$file" $dir -Force
    }
}
foreach($id in 'volcengine','opencode','codex','deepseek'){
    $dir=New-Item -ItemType Directory -Force "$dest\providers\$id"
    Copy-Item "$native\Plugins\providers\$id\provider.dll" $dir -Force
    Copy-Item "$PSScriptRoot\providers\$id\plugin.json" $dir -Force
}
$cc=New-Item -ItemType Directory -Force "$dest\providers\commandcode"
Copy-Item "$PSScriptRoot\providers\commandcode\provider.json" $cc -Force
Copy-Item "$PSScriptRoot\providers\commandcode\logo.png" $cc -Force
$ag=New-Item -ItemType Directory -Force "$dest\providers\antigravity"
Copy-Item "$PSScriptRoot\providers\antigravity\provider.json" $ag -Force
Copy-Item "$PSScriptRoot\providers\antigravity\logo.png" $ag -Force
& "$PSScriptRoot\build-adapters.ps1" -Destination "$dest\providers" -HostDll "$Destination\CCMonitor.V4.Prototype.dll"
