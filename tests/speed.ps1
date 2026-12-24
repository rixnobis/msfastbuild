# The same build with msfastbuild alone and inside Visual Studio, twice each and in turns: is Visual Studio slower, and what uses the processors then?
# speed.ps1 -Vsix FILE -Tool msfastbuild.exe -FBuild FBuild.exe -Solution FILE [-Work DIR]      Windows PowerShell, not pwsh.
param([Parameter(Mandatory)][string]$Vsix, [Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [Parameter(Mandatory)][string]$Solution, [string]$Work = "$env:TEMP\msfastbuild-speed")
. "$PSScriptRoot\ide.ps1"
$top = Split-Path $Solution
$aside = "$env:TEMP\msfastbuild-pristine"
$name = [IO.Path]::GetFileNameWithoutExtension($Solution)
$bff = "$top\.vs\msfastbuild\$name-Release-x64\build.bff"

# Processor time of each program since the last call. Those that ended in between are missing: most of the compilers.
$script:used = @{}
function Used {
    $now = @{}; $sum = @{}
    Get-CimInstance Win32_Process | ForEach-Object { $now["$($_.ProcessId) $($_.CreationDate.Ticks)"] = $_.Name, (($_.KernelModeTime + $_.UserModeTime) / 1e7) }
    foreach ($k in $now.Keys) { $was = if ($script:used[$k]) { $script:used[$k][1] } else { 0 }; $sum[$now[$k][0]] += $now[$k][1] - $was }
    $script:used = $now
    ($sum.GetEnumerator() | Where-Object Value -ge 3 | Sort-Object Value -Descending | Select-Object -First 9 | ForEach-Object { "$($_.Key) $([int]$_.Value)" }) -join ', '
}
function Fresh { robocopy $aside $top /MIR /MT:16 /NFL /NDL /NJH /NJS /NP | Out-Null; Start-Sleep 20; $null = Used }
function Report($what, $lines, $start) {
    "== ${what}: $([int]([DateTime]::UtcNow - $start).TotalSeconds) s, $(@(Get-ChildItem $top -Recurse -File -Filter *.obj | Where-Object LastWriteTimeUtc -ge $start).Count) objects"
    $lines | Select-String '^Time: ' | ForEach-Object { "      $($_.Line)" }
    "      seconds of processor time: $(Used)"
}
function Alone($n) {
    Fresh
    $env:FASTBUILD_TEMP_PATH = "$Work\temp"; New-Item -ItemType Directory $env:FASTBUILD_TEMP_PATH -Force | Out-Null
    $start = [DateTime]::UtcNow
    # As the extension calls it.
    & $Tool -s $Solution -c Release -f x64 -o $bff -b $FBuild '-a-monitor -noprogress' > "$Work\alone-$n.log"
    Check "alone, $n" $LASTEXITCODE 0
    Remove-Item Env:FASTBUILD_TEMP_PATH
    Report "alone, $n" (Get-Content "$Work\alone-$n.log") $start
}
function Inside($n) {
    Fresh
    Start-VisualStudio $Solution
    try {
        Check 'the command is there' (HasCommand) $true
        Check 'the configuration' (T { [Ide]::Configure($dte, 'Release', 'x64') }) 'Release|x64'
        Clear-Panes
        $start = [DateTime]::UtcNow
        Run 'FASTBuild.BuildSolution'
        $null = Until 5400 { (Pane 'FASTBuild') -match '(?m)^Time: ' }
        $lines = (Pane 'FASTBuild') -split "`r?`n"
        $lines | Set-Content "$Work\inside-$n.log"
        Report "in Visual Studio, $n" $lines $start
        Finish 600
        Check "in Visual Studio, $n" $result 'FASTBuild is done'
    } finally { Stop-VisualStudio }
}

mkdir $Work -Force | Out-Null
robocopy $top $aside /MIR /MT:16 /NFL /NDL /NJH /NJS /NP | Out-Null
mkdir (Split-Path $bff) -Force | Out-Null; Copy-Item -Recurse "$top\.vs" $aside -Force
Install-Extension
try { Alone 1; Inside 1; Alone 2; Inside 2 } catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'stopped-here' }
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
