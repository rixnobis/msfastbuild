# Builds the test solution with msfastbuild -t and checks what Visual Studio rebuilds afterwards.
# run.ps1 -Tool msfastbuild.exe -FBuild FBuild.exe [-Work DIR]
param([Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [string]$Work = "$env:TEMP\msfastbuild-tests")
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
$msbuild = "$vs\MSBuild\Current\Bin\amd64\MSBuild.exe"
$devenv = "$vs\Common7\IDE\devenv.com"
$script:failed = 0

function Check($what, $is, $want) {
    if ("$is" -eq "$want") { "ok    $what" } else { "FAIL  $what`n        is:   $is`n        want: $want"; $script:failed++ }
}
# Runs a command and names the outputs it wrote.
function Written($log, $block) {
    $start = [DateTime]::UtcNow; Start-Sleep -Milliseconds 100
    & $block > "$log.log" 2>&1
    $script:rc = $LASTEXITCODE
    $names = Get-ChildItem x64 -Recurse -File -Include *.obj, *.res, *.lib, *.exe | Where-Object LastWriteTimeUtc -ge $start | ForEach-Object Name | Sort-Object
    if ($script:rc -ne 0) { Get-Content "$log.log" -Tail 40 | Out-Host }
    return "rc=$script:rc $($names -join ' ')".Trim()
}
function Fresh {
    Set-Location $env:TEMP
    if (Test-Path $Work) { Remove-Item $Work -Recurse -Force }
    Copy-Item "$PSScriptRoot\small" $Work -Recurse
    Set-Location $Work
}
function Edit($file) { Add-Content $file '// edited' }

$all = 'rc=0 a.obj app.exe app.res b.obj biglibraryname1234.lib main.obj other.obj'
foreach ($mode in '', '-z') {
    Fresh
    "== -o -t $mode"
    $flags = @('-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-o', 'small.bff', '-t', '-b', $FBuild, '-a-summary') + @($mode | Where-Object { $_ })
    Check 'first build makes everything' (Written 'first' { & $Tool @flags }) $all
    Check 'FASTBuild compiled it, not MSBuild' (@(Select-String 'building .*: ' first.log).Count) 0
    Check 'the program runs' (& x64\Release\app.exe) 7
    Check 'MSBuild has nothing to do' (Written 'msbuild' { & $msbuild small.sln /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }) 'rc=0'
    Check 'Visual Studio has nothing to do' (Written 'devenv' { & $devenv small.sln /build 'Release|x64' }) 'rc=0'
    Check 'and knows it without asking MSBuild' (@(Select-String '0 succeeded.* 2 up-to-date' devenv.log).Count) 1
    Edit 'only a.h'
    Check 'edited header, Visual Studio' (Written 'header' { & $devenv small.sln /build 'Release|x64' }) 'rc=0 a.obj app.exe biglibraryname1234.lib'
    Edit 'other.cc'
    Check 'edited source, MSBuild' (Written 'source' { & $msbuild small.sln /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }) 'rc=0 app.exe other.obj'
    # FASTBuild has not seen the edit of other.cc yet, so it compiles that one too.
    Edit 'common.h'
    Check 'edited shared header, msfastbuild' (Written 'again' { & $Tool @flags }) $all.Replace(' app.res', '')
    Check 'then nothing in Visual Studio' (Written 'devenv2' { & $devenv small.sln /build 'Release|x64' }) 'rc=0'
}
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
