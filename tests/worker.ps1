# Another machine on which nothing compiles must not hold up a build. The other machine is this one, with FASTBuild's worker.
# worker.ps1 -Tool msfastbuild.exe -FBuild FBuild.exe [-Work DIR]      FBuildWorker.exe has to be beside FBuild.exe.
param([Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [string]$Work = "$env:TEMP\msfastbuild-worker")
$script:failed = 0
function Check($what, $is, $want) {
    if ("$is" -eq "$want") { "ok    $what" } else { "FAIL  $what`n        is:   $is`n        want: $want"; $script:failed++ }
}
function Build($name) {
    $script:log = "$Work\$name.log"
    if (Test-Path x64) { Remove-Item x64 -Recurse -Force }
    # One job here at a time, so that the other machine gets most of them.
    & $Tool -s slow.sln -c Release -f x64 -b $FBuild '-a-dist -nolocalrace -j1' 2>&1 | Out-File $script:log
    $LASTEXITCODE
}
function Lines($pattern) { @(Get-Content $script:log | Where-Object { $_ -match $pattern }) }

if (Test-Path $Work) { Remove-Item $Work -Recurse -Force }
$null = New-Item -ItemType Directory "$Work\there" -Force
Copy-Item "$PSScriptRoot\slow" "$Work\slow" -Recurse
Set-Location "$Work\slow"
1..24 | ForEach-Object { Set-Content "f$_.cc" "#include <map>`n#include <string>`nint f$_(const char* s) { std::map<std::string, int> m; m[s] = 1; return m[s]; }" }

$env:FASTBUILD_TEMP_PATH = "$Work\there"
$worker = Start-Process (Join-Path (Split-Path $FBuild) 'FBuildWorker.exe') '-console -mode=dedicated -cpus=4 -nosubprocess' -PassThru -WindowStyle Hidden
Remove-Item Env:FASTBUILD_TEMP_PATH
$env:FASTBUILD_WORKERS = '127.0.0.1'
try {
    for ($k = 0; $k -lt 60 -and -not (Get-NetTCPConnection -LocalPort 31264 -State Listen -ErrorAction Ignore); $k++) { Start-Sleep 1 }
    "== a machine that works"
    Check 'it builds' (Build 'good') 0
    Check 'the other machine had most of it' ((Lines '<REMOTE: 127\.0\.0\.1>').Count -gt 12) $true
    Check 'nothing is said about it' (Lines '^Machine ') ''
    Check 'the program runs' (& .\x64\Release\slow.exe) 24

    "== a mistake in every file"
    $code = @{}; Get-ChildItem f*.cc | ForEach-Object { $code[$_.FullName] = Get-Content $_ -Raw; Add-Content $_ 'int wrong = notDeclared;' }
    Check 'the build fails' ((Build 'mistake') -ne 0) $true
    # So little was built here that it can take a second try to know.
    Check 'the machine is not to blame' (Lines '^Machine .* was left out') ''
    foreach ($file in $code.Keys) { Set-Content $file $code[$file] -NoNewline }

    "== a compiler that is broken there"
    $dll = @(Get-ChildItem "$Work\there" -Recurse -Filter c2.dll)
    Check 'the compiler is there' ($dll.Count -ge 1) $true
    $dll | ForEach-Object { icacls $_.FullName /deny '*S-1-1-0:(RX)' | Out-Null }
    Check 'it builds' (Build 'broken') 0
    Lines '^Machine ' | ForEach-Object { "      $_" }
    Check 'the machine is named' ((Lines '^Machine 127\.0\.0\.1 failed \d+ of its \d+ jobs, the first with: .*error').Count) 1
    Check 'and left out' ((Lines '^Machine 127\.0\.0\.1 was left out').Count) 1
    Check 'nothing is left to MSBuild' (Lines '^MSBuild builds alone|^Left to MSBuild|^\s+building ') ''
    Check 'the program runs' (& .\x64\Release\slow.exe) 24
    $dll | ForEach-Object { icacls $_.FullName /remove:d '*S-1-1-0' | Out-Null }
} finally { Stop-Process $worker -Force; Remove-Item Env:FASTBUILD_WORKERS }
Set-Location $PSScriptRoot
if ($script:failed) { Get-ChildItem "$Work\*.log" | ForEach-Object { "---- $($_.Name)"; Get-Content $_ -Tail 120 }; "$script:failed failed"; exit 1 }
'all passed'
