# A CMake project opened as a folder: FASTBuild says what to do, Visual Studio builds as ever, and what it says to do works.
# folder.ps1 -Vsix msfastbuild.vsix [-Work DIR]      Windows PowerShell, not pwsh.
param([Parameter(Mandatory)][string]$Vsix, [string]$Work = "$env:TEMP\msfastbuild-folder")
. "$PSScriptRoot\ide.ps1"
function Panes { T { [Ide]::Panes($dte) } }
function Built { @(Get-ChildItem out -Recurse -Filter app.exe -ErrorAction Ignore).Count -gt 0 }

Install-Extension
$folder = "$Work\a folder"
Copy-Item "$PSScriptRoot\folder" $folder -Recurse; Set-Location $folder
$commands = @()
try {
    "== a folder"
    Start-VisualStudio $folder -Folder
    Check 'CMake is through' (Until 300 { (Pane 'CMake') -match 'generation finished' }) $true
    "      panes: $(Panes)"
    "      the command, before anything of ours was used: $(T { $dte.Commands.Item('FASTBuild.BuildSolution').IsAvailable })"
    Run 'FASTBuild.Window'
    Check 'the command is there' (HasCommand 60) $true
    Picture 'folder-1-open'
    Run 'FASTBuild.BuildSolution'
    $null = Until 60 { (Pane 'FASTBuild').Trim() }; Start-Sleep 5
    Picture 'folder-2-asked'
    $said = Pane 'FASTBuild'
    $said -split "`r?`n" | ForEach-Object { "      | $_" }
    Check 'no exception' ($said -match 'could not be used|Object reference') $false
    $commands = @($said -split "`r?`n" | Where-Object { $_ -match '^\s+cmake ' } | ForEach-Object Trim)
    Check 'it says how to get a solution' $commands.Count 1
    Check 'and builds nothing' (Built) $false

    "== with FASTBuild before Visual Studio's own commands"
    T { [Ide]::Option($dte, 'BeforeVisualStudio', $true) }
    Clear-Panes; Run 'Build.BuildSolution'
    Check 'Visual Studio builds' (Until 180 { (Pane 'Build') -match 'Build All succeeded|=+ ' }) $true
    (Pane 'Build') -split "`r?`n" | Select-Object -Last 6 | ForEach-Object { "      | $_" }
    Check 'the program is there' (Built) $true
    Check 'and FASTBuild says nothing' (Pane 'FASTBuild').Trim() ''
    Picture 'folder-3-built'
    T { [Ide]::Option($dte, 'BeforeVisualStudio', $false) }
} catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'folder-stopped-here'; try { Pane 'FASTBuild' } catch { } }
finally { Stop-VisualStudio }

if ($commands.Count -eq 1) {
    "== what it said to do"
    # As in the terminal of Visual Studio, which has its own CMake.
    $env:PATH = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin;$env:PATH"
    $ErrorActionPreference = 'Continue'
    Invoke-Expression $commands[0] 2>&1 | Select-Object -Last 3 | ForEach-Object { "      | $_" }
    Check 'CMake makes a solution' $LASTEXITCODE 0
    $ErrorActionPreference = 'Stop'
    try {
        $solution = (Get-ChildItem $folder -Recurse -Depth 1 -Include *.sln, *.slnx | Select-Object -First 1).FullName
        Start-VisualStudio $solution
        $null = HasCommand
        Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
        Picture 'folder-4-solution'
        Check 'FASTBuild builds it' $result 'FASTBuild is done'
        Check 'then Visual Studio finds nothing to do' ((Summary) -match '^Build: 0 succeeded, 0 failed, [23] up-to-date') $true
        "      $(Summary)"
        & (Get-ChildItem $folder\build-vs -Recurse -Filter app.exe | Select-Object -First 1).FullName
        Check 'the program runs' $LASTEXITCODE 7
    } catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'folder-stopped-here-2'; try { Pane 'FASTBuild' } catch { } }
    finally { Stop-VisualStudio }
}
Remove-Extension
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
exit 0 # And not what the program ended with.
