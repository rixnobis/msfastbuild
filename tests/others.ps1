# Builds a solution of somebody else with msfastbuild, in a fresh checkout. MSBuild and Visual Studio must have nothing left to do.
# others.ps1 -Tool msfastbuild.exe -FBuild FBuild.exe -Solution FILE [-Config NAME] [-Platform NAME] [-Mode ninja] [-Logs DIR] [-Compare]
# -Compare: MSBuild builds it alone first, and what the tracking files say afterwards must be the same.
param([Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [Parameter(Mandatory)][string]$Solution, [string]$Config = 'Release', [string]$Platform = 'x64', [string]$Mode, [string]$Logs = "$env:TEMP\others-logs", [switch]$Compare)
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
$msbuild = "$vs\MSBuild\Current\Bin\amd64\MSBuild.exe"
$devenv = "$vs\Common7\IDE\devenv.com"
New-Item -ItemType Directory $Logs -Force | Out-Null
$script:failed = 0

# Runs a command; $script:new are the outputs it wrote.
function Written($name, $block) {
    $start = [DateTime]::UtcNow; Start-Sleep -Milliseconds 100
    & $block > "$Logs\$name.log" 2>&1
    $script:rc = $LASTEXITCODE
    $secs = [int]([DateTime]::UtcNow - $start).TotalSeconds
    $script:new = @(Get-ChildItem . -Recurse -File -Include *.obj, *.res, *.lib, *.exe, *.dll, *.pch, *.ifc, *.winmd | Where-Object { $_.LastWriteTimeUtc -ge $start -and $_.FullName -notmatch $random })
    $counts = ($new | Group-Object Extension | Sort-Object Name | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', '
    "== ${name}: rc=$rc, $secs s, written: $(if ($counts) { $counts } else { 'nothing' })"
}
# Names that are new in every build, and what vcpkg leaves of packages it built itself.
$random = '_wpftmp\\|\\\.winmd_cache\\|\\vcpkg\\blds\\|\\qt\\qmake\\[0-9a-f]{32}\\|\.Up2Date$'
function Everything { Get-ChildItem . -Recurse -File -Force -Exclude *.tlog, *.lastbuildstate, *.recipe, *.ipdb, *.iobj, *.ilk | Where-Object { $_.FullName -notmatch '\\(\.git|\.vs|msfastbuild-test)\\' -and $_.FullName -notmatch $random } | ForEach-Object { $_.FullName.Substring("$pwd".Length) } | Sort-Object }
function Programs { $h = @{}; Get-ChildItem . -Recurse -File -Include *.exe, *.dll | Where-Object FullName -notmatch '\\(\.git|\.vs|msfastbuild-test)\\' | ForEach-Object { $h[$_.FullName.Substring("$pwd".Length)] = $_.Length }; $h }
function Fail($what) { "FAIL  $what"; $script:failed++ }
function Show($log, $pattern, $most = 25) {
    $found = @(Select-String $pattern "$Logs\$log.log" | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique)
    $found | Select-Object -First $most | ForEach-Object { "      $($_.Substring(0, [Math]::Min(300, $_.Length)))" }
    if ($found.Count -gt $most) { "      and $($found.Count - $most) more" }
}

$ext = if ($Mode -match 'ninja') { 'ninja' } else { 'bff' }
$flags = '-s', $Solution, '-c', $Config, '-f', $Platform, '-o', "msfastbuild-test\build.$ext", '-b', $FBuild
if ($Compare) {
    # In the same directory, as the names are in the tracking files; then everything is put back.
    $aside = "$(Split-Path $pwd)\others-pristine"
    robocopy . $aside /MIR /MT:16 /XD .git /NFL /NDL /NJH /NJS /NP | Out-Null
    Written 'reference' { & $msbuild $Solution /m /nologo /nr:false "/p:Configuration=$Config" "/p:Platform=$Platform" }
    Written 'reference-again' { & $msbuild $Solution /m /nologo /nr:false "/p:Configuration=$Config" "/p:Platform=$Platform" }
    robocopy . "$Logs\reference" *.tlog /S /MT:16 /XD .git /NFL /NDL /NJH /NJS /NP | Out-Null
    Everything > "$Logs\files-reference.txt"
    $sizes = Programs
    # robocopy would go through links to directories and delete what they point to.
    Get-ChildItem . -Recurse -Force -Directory -Attributes ReparsePoint | ForEach-Object { $_.Delete() }
    robocopy $aside . /MIR /MT:16 /XD .git /NFL /NDL /NJH /NJS /NP | Out-Null
    "      and put back: $(@(Get-ChildItem . -Recurse -File -Include *.obj, *.tlog).Count) objects and tracking files left"
}
Written 'first' { & $Tool @flags }
Show 'first' '^MSBuild asked|^MSBuild builds alone|^Time: |PROBLEM: |^Cache|FBuild: (OK|Error)'
Show 'first' '^Left to MSBuild'
if (Select-String '^MSBuild builds alone' "$Logs\first.log") { Fail 'msfastbuild gave up' }
Show 'first' '^\s+building .*: '
Show 'first' '(^|\s|\))(fatal )?error [A-Z]+\d+ ?:' 15
if ($rc) {
    Written 'alone' { & $msbuild $Solution /m /nologo /nr:false "/p:Configuration=$Config" "/p:Platform=$Platform" }
    if ($rc) { 'MSBuild alone fails here too:'; Show 'alone' '(^|\s|\))(fatal )?error [A-Z]+\d+ ?:' 15 } else { Fail 'MSBuild alone can build it' }
}
Written 'msbuild' { & $msbuild $Solution /m /nologo /nr:false "/p:Configuration=$Config" "/p:Platform=$Platform" }
$left = @($new | ForEach-Object FullName)
# What MSBuild does every time, it does for itself too.
if ($left) { Written 'msbuild-again' { & $msbuild $Solution /m /nologo /nr:false "/p:Configuration=$Config" "/p:Platform=$Platform" } }
$always = @($new | ForEach-Object FullName)
$more = @($left | Where-Object { $_ -notin $always })
if ($more) { Fail "MSBuild built $($more.Count) more"; $more | Select-Object -First 20 | ForEach-Object { "      $_" } }
if ($Compare) {
    Everything > "$Logs\files-ours.txt"
    # Tracking files have other names for each process, and some files are only there while something is unfinished.
    $lost = @(Compare-Object (Get-Content "$Logs\files-reference.txt") (Get-Content "$Logs\files-ours.txt") | Where-Object SideIndicator -eq '<=' | ForEach-Object InputObject)
    $now = Programs
    $other = @($sizes.Keys | Where-Object { $now[$_] -and [Math]::Abs($now[$_] - $sizes[$_]) -gt [Math]::Max(1024, $sizes[$_] / 100) } | Sort-Object)
    "      $($sizes.Count) programs and DLLs, $($other.Count) of another size"
    if ($other) { Fail 'not the size MSBuild makes them'; $other | Select-Object -First 25 | ForEach-Object { "      $($sizes[$_]) -> $($now[$_])  $_" } }
    if ($lost) { Fail "$($lost.Count) files that MSBuild makes are missing"; $lost | Select-Object -First 25 | ForEach-Object { "      $_" } }
}
if ($Compare) { robocopy . "$Logs\ours" *.tlog /S /MT:16 /XD .git /NFL /NDL /NJH /NJS /NP | Out-Null; & "$PSScriptRoot\tlogs.ps1" -Want "$Logs\reference" -Have "$Logs\ours"; if ($LASTEXITCODE) { $script:failed++ } }
Written 'devenv' { & $devenv $Solution /build "$Config|$Platform" }
$left = @($new | ForEach-Object FullName); $first = Show 'devenv' 'up-to-date'; $first
if ($left) {
    Written 'devenv-again' { & $devenv $Solution /build "$Config|$Platform" }
    Show 'devenv-again' 'up-to-date'
    $always = @($new | ForEach-Object FullName)
    $more = @($left | Where-Object { $_ -notin $always })
    if ($more) { Fail "Visual Studio built $($more.Count) more"; $more | Select-Object -First 20 | ForEach-Object { "      $_" } }
}
Written 'again' { & $Tool @flags }
Show 'again' '^Asking|^Time: '
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
exit 0 # And not what the last build ended with.
