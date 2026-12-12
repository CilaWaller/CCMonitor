param([string]$Gcc="gcc.exe")
$ErrorActionPreference="Stop"
$dir=New-Item -ItemType Directory -Force "$PSScriptRoot\..\lagoon"
& $Gcc -O2 -shared "$PSScriptRoot\Example.c" "$PSScriptRoot\canvas.c" -o "$dir\saver.dll" -ld2d1 -ldwrite -lole32 -luuid -lgdi32 -luser32 -lshell32
if($LASTEXITCODE){throw "Compiler failed"}
'{"Id":"lagoon","Name":"Lagoon","Version":1}' | Set-Content "$dir\plugin.json" -Encoding utf8
Add-Type -AssemblyName System.Drawing
$old=$env:CCMONITOR_SAVER_DEMO
$env:CCMONITOR_SAVER_DEMO='1'
try{
    $psi=[Diagnostics.ProcessStartInfo]::new((Resolve-Path "$PSScriptRoot\..\..\..\CCMonitor.scr").Path)
    $psi.UseShellExecute=$false
    $psi.CreateNoWindow=$true
    $psi.Arguments='/dump "'+$dir.FullName+'\preview.bmp" 960 540 10 /theme:lagoon'
    $psi.Environment['APPDATA']=$dir.FullName
    $p=[Diagnostics.Process]::Start($psi)
    if(!$p.WaitForExit(30000) -or $p.ExitCode){throw "Preview failed"}
    $im=[Drawing.Bitmap]::FromFile("$dir\preview.bmp")
    try{$im.Save("$dir\preview.png",[Drawing.Imaging.ImageFormat]::Png)}finally{$im.Dispose()}
}finally{$env:CCMONITOR_SAVER_DEMO=$old}
