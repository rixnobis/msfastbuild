# Builds a large solution with msfastbuild and checks that MSBuild and Visual Studio then find nothing to do.
# large.ps1 -Tool msfastbuild.exe -FBuild FBuild.exe -Solution FILE -Config NAME [-Mode -z|ninja] [-Edit FILE]
param([Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [Parameter(Mandatory)][string]$Solution, [string]$Config = 'Release', [string]$Mode, [string]$Edit)
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
$msbuild = "$vs\MSBuild\Current\Bin\amd64\MSBuild.exe"
$devenv = "$vs\Common7\IDE\devenv.com"
$logs = New-Item -ItemType Directory "$env:RUNNER_TEMP\large-logs" -Force
$script:failed = 0

function Written($name, $most, $block) {
    $start = [DateTime]::UtcNow; Start-Sleep -Milliseconds 100
    & $block > "$logs\$name.log" 2>&1
    $rc = $LASTEXITCODE
    $secs = [int]([DateTime]::UtcNow - $start).TotalSeconds
    $new = @(Get-ChildItem . -Recurse -File -Include *.obj, *.res, *.lib, *.exe, *.dll, *.pch | Where-Object LastWriteTimeUtc -ge $start)
    $counts = ($new | Group-Object Extension | Sort-Object Name | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', '
    $good = $rc -eq 0 -and ($most -lt 0 -or $new.Count -le $most)
    if (-not $good) { $script:failed++ }
    "$(if ($good) { 'ok  ' } else { 'FAIL' }) ${name}: rc=$rc, $secs s, written: $(if ($counts) { $counts } else { 'nothing' })"
    if (-not $good) { Get-Content "$logs\$name.log" -Tail 60; $new | Select-Object -First 20 | ForEach-Object { "     $($_.FullName)" } }
}
$ext = if ($Mode -match 'ninja') { 'ninja' } else { 'bff' }
$flags = @('-s', $Solution, '-c', $Config, '-f', 'x64', '-o', "large.$ext", '-b', $FBuild, '-a-summary') + $(if ($Mode -eq '-z') { '-z' })
Written 'first' -1 { & $Tool @flags }
Select-String '^MSBuild asked|^Left to MSBuild|^MSBuild (links|builds) |  building .*: |: error ' "$logs\first.log" | Select-Object -First 80 | ForEach-Object { "     $($_.Line.Trim())" }
Select-String '^(--- Summary|Build:| - (Object|Library|Exe|DLL) |Time:| - (Real|Local))' "$logs\first.log" | ForEach-Object { "     $($_.Line.Trim())" }
Written 'msbuild' 0 { & $msbuild $Solution /m /nologo /nr:false "/p:Configuration=$Config" /p:Platform=x64 }
Written 'devenv' 0 { & $devenv $Solution /build "$Config|x64" }
Select-String 'up-to-date' "$logs\devenv.log" | ForEach-Object { "     $($_.Line.Trim())" }
if ($Edit) { Add-Content $Edit '// edited'; Written 'edited' -1 { & $devenv $Solution /build "$Config|x64" } }
Written 'again' -1 { & $Tool @flags }
Select-String '^Time: command' "$logs\first.log", "$logs\again.log" | ForEach-Object { "     $($_.Filename): $($_.Line)" }
Written 'devenv2' 0 { & $devenv $Solution /build "$Config|x64" }
exit $script:failed
