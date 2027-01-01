# Installs the extension and uses it in Visual Studio, through its automation object.
# extension.ps1 -Vsix msfastbuild.vsix [-Work DIR]      Windows PowerShell, not pwsh.
param([Parameter(Mandatory)][string]$Vsix, [string]$Work = "$env:TEMP\msfastbuild-extension")
. "$PSScriptRoot\ide.ps1"

Install-Extension

"== building a solution"
$folder = "$Work\sm$([char]0xe4)ll one"
Copy-Item "$PSScriptRoot\small" $folder -Recurse; Copy-Item "$PSScriptRoot\slow" "$Work\slow" -Recurse
Set-Location $folder
try {
    Start-VisualStudio "$folder\small.sln"
    $there = HasCommand
    Picture '1-open'
    Check 'the command is there' $there $true
    if (-not $there) { throw 'no command' }
    Run 'FASTBuild.BuildSolution'; Finish
    Picture '2-built'
    Pane 'FASTBuild' | Set-Content "$Work\pane.txt"
    Check 'it builds' $result 'FASTBuild is done'
    Check 'through FASTBuild' ((Pane 'FASTBuild') -match 'MSBuild asked for 5 objects and 2 libraries') $true
    Check 'the program runs' (& .\x64\Release\app.exe) 7
    "      $(Summary)"
    Check 'then Visual Studio finds nothing to do' ((Summary) -match '^Build: 0 succeeded, 0 failed, 2 up-to-date') $true

    "== a mistake in the code"
    $code = [IO.File]::ReadAllText("$pwd\other.cc")
    [IO.File]::WriteAllText("$pwd\other.cc", $code + "`r`nint wrong() { return notDeclared; }`r`n")
    $line = (Select-String notDeclared other.cc).LineNumber
    Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
    Picture '3-mistake'
    Check 'the build fails' $result 'Build failed'
    $errors = @(T { [Ide]::Errors($dte) })
    $errors | ForEach-Object { "      $_" }
    $about = @($errors | Where-Object { $_ -match 'notDeclared' })
    Check 'the error list has it, once, with its place' (($about -replace '^(\S+ \d+).*', '$1') -join '; ') "other.cc $line"
    if ($about) { T { [Ide]::Open($dte, 1 + [Array]::IndexOf($errors, $about[0])) }; Check 'a double click goes there' (T { "$($dte.ActiveDocument.Name) $($dte.ActiveDocument.Selection.ActivePoint.Line)" }) "other.cc $line" }
    [IO.File]::WriteAllText("$pwd\other.cc", $code)

    "== typed, and not saved"
    # Not other.cc, whose old text the editor may still have.
    T { $null = $dte.ItemOperations.OpenFile("$pwd\main.cc") }
    T { $s = $dte.ActiveDocument.Selection; $s.EndOfDocument($false); $s.Insert('// typed') }
    Check 'it is not on the disk yet' ([IO.File]::ReadAllText("$pwd\main.cc") -match 'typed') $false
    Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
    Check 'it builds' $result 'FASTBuild is done'
    Check 'what was typed' ([IO.File]::ReadAllText("$pwd\main.cc") -match 'typed') $true
    Check 'then Visual Studio finds nothing to do' ((Summary) -match '^Build: 0 succeeded, 0 failed, 2 up-to-date') $true

    "== one project"
    Clear-Panes
    T { [Ide]::Select($dte, 'small\app') }
    Run 'FASTBuild.BuildProject'; Finish
    Check 'it builds' $result 'FASTBuild is done'
    Check 'and names the project' ((Pane 'FASTBuild') -match 'Building app, Release\|x64') $true

    "== a cache, with nothing but the option"
    T { [Ide]::Option($dte, 'Cache', $true) }
    foreach ($time in 'filled', 'used') {
        Clear-Panes; Run 'Build.CleanSolution'; $null = Until 60 { (Pane 'Build') -match '=+ Clean: ' }
        Check 'the program is gone' (Test-Path x64\Release\app.exe) $false
        Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
        Check "the cache is $time" ((Pane 'FASTBuild') -match '<CACHE>') ($time -eq 'used')
        Check 'then Visual Studio finds nothing to do' ((Summary) -match '^Build: 0 succeeded, 0 failed, 2 up-to-date') $true
    }
    T { [Ide]::Option($dte, 'Cache', $false) }

    "== other machines, and none is there"
    $null = New-Item -ItemType Directory "$Work\share\main\22.windows" -Force
    # Set aside for documentation, so nobody has it.
    Set-Content "$Work\share\main\22.windows\192.0.2.1" "Version: v1.15`nHost Name: gone"
    T { [Ide]::Option($dte, 'Distribute', $true) }; T { [Ide]::Option($dte, 'BrokeragePath', "$Work\share") }
    Edit other.cc '// alone'
    Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
    Check 'it builds' $result 'FASTBuild is done'
    $want = "No other machine helps: gone (192.0.2.1) doesn't answer. Listed in $Work\share."
    Check 'the window says so' (Written 'No other machine helps') $want
    Picture '4-alone'
    Check 'and the output' ((Pane 'FASTBuild').Contains($want)) $true
    T { [Ide]::Option($dte, 'Distribute', $false) }; T { [Ide]::Option($dte, 'BrokeragePath', '') }
    Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
    Check 'not when no other machine is wanted' (Written 'No other machine helps') ''

    "== FASTBuild before Visual Studio's own commands"
    T { [Ide]::Option($dte, 'BeforeVisualStudio', $true) }
    Edit other.cc '// edited'
    Clear-Panes; Run 'Build.BuildSolution'; Finish
    Check 'Build Solution' $result 'FASTBuild is done'
    "      $(Summary)"
    Check 'and Visual Studio after it' ((Summary) -match '0 succeeded, 0 failed, 2 up-to-date') $true
    Edit other.cc '// edited again'
    T { [Ide]::StartWith($dte, 'app.vcxproj') }
    Clear-Panes; Run 'Debug.Start'; Finish
    Check 'F5' $result 'FASTBuild is done'
    Check 'the program started' (Until 60 { (Pane 'Debug') -match 'app\.exe.*exited with code 0' }) $true
    Picture '4-started'
} catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'stopped-here'; try { Pane 'FASTBuild' } catch { } }
finally { Stop-VisualStudio }

"== cancelling"
Set-Location "$Work\slow"
1..24 | ForEach-Object { Set-Content "f$_.cc" "#include <regex>`n#include <windows.h>`nint f$_(const char* s) { return std::regex_match(s, std::regex(`"a+$_`")); }" }
try {
    # The new kind of solution file.
    $id = (Select-String '^Project.*"(\{[^}]+\})"' slow.sln).Matches[0].Groups[1].Value.Trim('{}').ToLower()
    Set-Content slow.slnx "<Solution><Configurations><Platform Name=`"x64`" /><BuildType Name=`"Release`" /></Configurations><Project Path=`"slow.vcxproj`" Id=`"$id`" /></Solution>"
    Remove-Item slow.sln
    # MSBuild needs longer for its answer while there is a file "rest".
    [IO.File]::WriteAllText("$pwd\slow.vcxproj", [IO.File]::ReadAllText("$pwd\slow.vcxproj").Replace('</Project>', '<Target Name="Rest" BeforeTargets="ClCompile"><Exec Command="ping -n 15 127.0.0.1 &gt;nul" Condition="Exists(''rest'')" /></Target></Project>'))
    Start-VisualStudio "$Work\slow\slow.slnx"
    $null = HasCommand

    "== what the window says before FASTBuild begins"
    Run 'FASTBuild.Window'
    Check 'nothing yet' (Says 'No build yet') $true
    Set-Content rest 'yes'
    Clear-Panes; Run 'FASTBuild.BuildSolution'
    Check 'it reads the projects' (Says 'Reading the projects, 0:') $true
    Picture '5-reading'
    Check 'and not that there is no build' (Written 'No build yet') ''
    Run 'FASTBuild.Cancel'; Finish 60
    Check 'it stops' $result 'Cancelled'
    Check 'and the window says so' (Says 'Cancelled after 0:') $true
    Picture '5-reading-cancelled'
    Remove-Item rest
    # As if another msfastbuild did this build.
    $of = ("$pwd\.vs\msfastbuild\slow-Release-x64\build.bff").ToLowerInvariant()
    $hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($of))
    $other = New-Object Threading.Mutex $true, ('msfastbuild-' + [BitConverter]::ToString($hash, 0, 6).Replace('-', '').ToLowerInvariant())
    Clear-Panes; Run 'FASTBuild.BuildSolution'
    Check 'it waits for the other one' (Says 'Waiting for another build of this solution, 0:') $true
    Picture '5-waiting'
    $other.ReleaseMutex(); $other.Dispose()

    "== cancelling while it compiles"
    Check 'the window counts' (Says 'Building, ') $true
    $null = Until 120 { @(Get-ChildItem x64\Release\*.obj -ErrorAction Ignore).Count -ge 6 }
    Picture '5-running'
    Run 'FASTBuild.Cancel'; Finish 30
    Picture '6-cancelled'
    Check 'the window says so' (Says 'Cancelled after 0:') $true
    Check 'it stops' $result 'Cancelled'
    Check 'before it was done' (Test-Path x64\Release\slow.exe) $false
    # So that it asks again, now with the log of the build before.
    Remove-Item .vs\msfastbuild\slow-Release-x64\build.bff.calls -Recurse
    Set-Content rest 'yes'
    Clear-Panes; Run 'FASTBuild.BuildSolution'
    Check 'the window is about the new build' (Says 'Reading the projects, 0:') $true
    Remove-Item rest
    Finish
    Check 'and builds the rest later' $result 'FASTBuild is done'
    Check 'the window says it is done' (Says 'FASTBuild is done after ') $true
    Check 'the program runs' (& .\x64\Release\slow.exe) 24
    Picture '7-slow'
} catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'stopped-here-2' }
finally { Stop-VisualStudio }

Remove-Extension
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
