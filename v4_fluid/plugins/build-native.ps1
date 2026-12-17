$ErrorActionPreference='Stop'
$tools=(Resolve-Path "$PSScriptRoot\..\..\v2_baseline\tools").Path
$old=$env:Path
try{
    $env:Path="$tools\cmake\bin;$tools\mingw64\bin;$old"
    $dir=(New-Item -ItemType Directory -Force "$PSScriptRoot\..\prototype\build\native413").FullName
    cmake -S "$PSScriptRoot\..\core_dll" -B $dir -G 'MinGW Makefiles' -DCMAKE_BUILD_TYPE=Release
    if($LASTEXITCODE){throw 'provider configure failed'}
    cmake --build $dir -- -j6
    if($LASTEXITCODE){throw 'provider build failed'}
    ctest --test-dir $dir -C Release --output-on-failure
    if($LASTEXITCODE){throw 'provider tests failed'}
}finally{$env:Path=$old}
