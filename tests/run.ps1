# Builds the test solutions with MSBuild alone and with msfastbuild, and compares what an edit rebuilds.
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
    $rc = $LASTEXITCODE
    $names = Get-ChildItem . -Recurse -File -Include *.obj, *.res, *.lib, *.exe, *.dll, *.pch | Where-Object LastWriteTimeUtc -ge $start | ForEach-Object Name | Sort-Object
    if ($rc -ne 0) { Get-Content "$log.log" -Tail 60 | Out-Host }
    return "rc=$rc $($names -join ' ')".Trim()
}
function Fresh($solution, $dir) {
    Set-Location $env:TEMP
    if (Test-Path "$Work\$dir") { Remove-Item "$Work\$dir" -Recurse -Force }
    New-Item -ItemType Directory $Work -Force | Out-Null
    Copy-Item "$PSScriptRoot\$solution" "$Work\$dir" -Recurse
    Set-Location "$Work\$dir"
}
function UpToDate($log) { Select-String '(\d+) up-to-date' "$log.log" | ForEach-Object { $_.Matches[0].Groups[1].Value } }
function VisualStudio($log) { Written $log { & $devenv "$solution.sln" /build "$config|x64" } }

$cases = @(
    @{ solution = 'small'; config = 'Release'; run = 'x64\Release\app.exe'; prints = '7'; edits = 'only a.h', 'other.cc', 'common.h' }
    @{ solution = 'hard'; config = 'Release'; run = 'out\Release\copied.exe', 'out\Release\app2.exe'; prints = 'hello there 42 43 7 5 8 9 1 1 2 app2 7'; edits = 'gen.in', 'onlyp2.h', 'inpch.h', 'sub\same.cc', 'dll.cc', 'add.asm', 'plain.c' }
    @{ solution = 'hard'; config = 'Debug'; run = 'out\Debug\copied.exe', 'out\Debug\app2.exe'; prints = 'hello there 42 43 7 5 8 9 1 1 2 app2 7'; edits = 'gen.in', 'onlyp2.h', 'sub\same.cc' }
)
foreach ($case in $cases) {
    $solution = $case.solution; $config = $case.config; $want = @{}
    Fresh $solution "$solution-$config-msbuild"
    $want.first = Written 'first' { & $msbuild "$solution.sln" /m /nologo /nr:false "/p:Configuration=$config" /p:Platform=x64 }
    $null = VisualStudio 'settle'; $null = VisualStudio 'settled'
    $want.current = UpToDate 'settled'
    foreach ($edit in $case.edits) { Add-Content $edit $(if ($edit -like '*.asm') { '; edited' } else { '// edited' }); $want[$edit] = VisualStudio 'edit' }

    foreach ($mode in '-t', '-t -z', '-x', '-x -z', 'ninja') {
        "== $solution $config $mode"
        Fresh $solution "$solution-$config$($mode -replace ' ')"
        $flags = @('-s', "$solution.sln", '-c', $config, '-f', 'x64', '-b', $FBuild, '-a-summary')
        $flags += if ($mode -eq 'ninja') { '-x', '-o', "$solution.ninja" } else { @('-o', "$solution.bff") + ($mode -split ' ') }
        Check 'first build makes everything' (Written 'first' { & $Tool @flags }) $want.first
        Select-String '^MSBuild asked|^Left to MSBuild|^MSBuild (links|builds) |  building .*: ' first.log | ForEach-Object { "      $($_.Line.Trim())" }
        Check 'the programs run' (($case.run | ForEach-Object { if (Test-Path $_) { & $_ } else { "no $_" } }) -join ' ') $case.prints
        Check 'MSBuild has nothing to do' (Written 'msbuild' { & $msbuild "$solution.sln" /nologo /nr:false "/p:Configuration=$config" /p:Platform=x64 }) 'rc=0'
        Check 'Visual Studio has nothing to do' (VisualStudio 'devenv') 'rc=0'
        Check 'and knows it without asking MSBuild' (UpToDate 'devenv') $want.current
        foreach ($edit in $case.edits) { Add-Content $edit $(if ($edit -like '*.asm') { '; edited' } else { '// edited' }); Check "edited $edit" (VisualStudio 'edit') $want[$edit] }
        Add-Content $case.edits[1] '// edited again'
        Check 'msfastbuild once more' ((Written 'again' { & $Tool @flags }) -replace ' .*') 'rc=0'
        Check 'then nothing in Visual Studio' (VisualStudio 'devenv2') 'rc=0'
        Check 'msfastbuild with nothing to do' (Written 'nothing' { & $Tool @flags }) 'rc=0'
        Check 'and without asking for the command lines again' @(Select-String '^Asking MSBuild' nothing.log).Count 0
    }
}
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
