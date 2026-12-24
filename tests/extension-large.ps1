# Builds a large solution with the extension in Visual Studio, then with FASTBuild before Visual Studio's own Build command.
# extension-large.ps1 -Vsix FILE -Solution FILE -Edit FILE -Want PATTERN [-Work DIR]      Windows PowerShell, not pwsh.
param([Parameter(Mandatory)][string]$Vsix, [Parameter(Mandatory)][string]$Solution, [Parameter(Mandatory)][string]$Edit, [Parameter(Mandatory)][string]$Want, [string]$Work = "$env:TEMP\msfastbuild-large")
. "$PSScriptRoot\ide.ps1"

function Objects($since) { @(Get-ChildItem $top -Recurse -File -Filter *.obj | Where-Object LastWriteTimeUtc -ge $since).Count }
function Timed($what, $command, $seconds, $every = 0) {
    Clear-Panes
    $start = [DateTime]::UtcNow
    Run $command; Finish $seconds $every
    Check $what $result 'FASTBuild is done'
    "      after $([int]([DateTime]::UtcNow - $start).TotalSeconds) s, $(Objects $start) objects written, then Visual Studio: $(Summary)"
    Pane 'FASTBuild' | Set-Content "$Work\$($what -replace '\W', '-').txt"
}

$top = Split-Path (Split-Path $Solution)
Install-Extension
try {
    Start-VisualStudio $Solution
    Check 'the command is there' (HasCommand) $true
    Check 'the configuration' (T { [Ide]::Configure($dte, 'Release', 'x64') }) 'Release|x64'
    Timed 'the first build' 'FASTBuild.BuildSolution' 5400 30
    Get-ChildItem "$env:TEMP\msfastbuild" -Recurse -Filter FastBuildLog.log | Sort-Object LastWriteTime | Select-Object -Last 1 | Copy-Item -Destination $Work
    Picture '1-built'
    Check 'then Visual Studio finds nothing to do' ((Summary) -match $Want) $true
    T { [Ide]::Option($dte, 'BeforeVisualStudio', $true) }
    Add-Content $Edit '// edited'
    Timed 'one edited file' 'Build.BuildSolution' 900
    Check 'then Visual Studio finds nothing to do' ((Summary) -match $Want) $true
    Timed 'nothing edited' 'Build.BuildSolution' 900
    Picture '2-edited'
} catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'stopped-here'; try { Pane 'FASTBuild' } catch { } }
finally { Stop-VisualStudio }
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
