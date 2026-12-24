# Installs the extension and uses it in Visual Studio, through its automation object.
# extension.ps1 -Vsix msfastbuild.vsix [-Work DIR]      Windows PowerShell, not pwsh.
param([Parameter(Mandatory)][string]$Vsix, [string]$Work = "$env:TEMP\msfastbuild-extension")
$ErrorActionPreference = 'Stop'
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
New-Item -ItemType Directory $Work -Force | Out-Null
$script:failed = 0
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class Display {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Mode {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; public short Spec, Driver, Size, Extra; public int Fields, X, Y, Orientation, Output;
        public short Color, Duplex, YResolution, TrueType, Collate; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form; public short LogPixels;
        public int Bits, Width, Height, Flags, Frequency, A, B, C, D, E, F, G, H; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string Device, int Number, ref Mode M);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettings(ref Mode M, int Flags);
    public static string Set(int Width, int Height) {
        var M = new Mode(); M.Size = (short)Marshal.SizeOf(typeof(Mode));
        if (!EnumDisplaySettings(null, -1, ref M)) return "unknown";
        M.Width = Width; M.Height = Height; M.Fields = 0x180000;
        return ChangeDisplaySettings(ref M, 0).ToString(); }
}
'@
"      screen: $([Display]::Set(1600, 900)) (0: 1600x900)"
(New-Object -ComObject Shell.Application).MinimizeAll()

function Check($what, $is, $want) {
    if ("$is" -eq "$want") { "ok    $what" } else { "FAIL  $what`n        is:   $is`n        want: $want"; $script:failed++ }
}
function Picture($name) {
    $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $i = New-Object Drawing.Bitmap $b.Width, $b.Height
    $g = [Drawing.Graphics]::FromImage($i)
    try { $g.CopyFromScreen($b.Location, [Drawing.Point]::Empty, $b.Size); $i.Save("$Work\$name.png") } catch { "      no picture: $_" }
    $g.Dispose(); $i.Dispose()
}
# Visual Studio turns calls down while it is busy.
function T([scriptblock]$f) {
    for ($k = 0; ; $k++) {
        try { return & $f } catch { if ($k -gt 120 -or $_.Exception.ToString() -notmatch '80010001|8001010A|rejected|busy') { throw }; Start-Sleep -Milliseconds 500 }
    }
}
function Until($seconds, [scriptblock]$f) {
    $t = [Diagnostics.Stopwatch]::StartNew()
    while ($t.Elapsed.TotalSeconds -lt $seconds) { if (T $f) { return $true }; Start-Sleep -Milliseconds 300 }
    return $false
}
function Panes { T { @($dte.Windows.Item('{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}').Object.OutputWindowPanes) } }
function Pane($name) {
    foreach ($p in Panes) {
        if ((T { $p.Name }) -eq $name) { return T { $d = $p.TextDocument; $d.StartPoint.CreateEditPoint().GetText($d.EndPoint) } }
    }
    ''
}
function Clear-Panes { foreach ($p in Panes) { if ((T { $p.Name }) -in 'Build', 'FASTBuild') { T { $p.Clear() } } } }
function Run($command) { T { $dte.ExecuteCommand($command) } }
# How our build ended, once Visual Studio's own is over too.
function Finish($seconds = 240) {
    $t = [Diagnostics.Stopwatch]::StartNew(); $script:result = 'no end'
    while ($t.Elapsed.TotalSeconds -lt $seconds) {
        if ((Pane 'FASTBuild') -match '(?m)^(FASTBuild is done|Build failed|Cancelled|msfastbuild ended|FASTBuild could not be used)') { $script:result = $Matches[1]; break }
        Start-Sleep -Milliseconds 300
    }
    if ($script:result -match '^FASTBuild|ended') { $null = Until 120 { (Summary) -ne 'none' } }
    Start-Sleep 1
}
function Summary { if ((Pane 'Build') -match '=+ (Build: .*?) =+') { $Matches[1] } else { 'none' } }
# The first start asks for an account and for colours.
function Answer($names) {
    $of = [Windows.Automation.AutomationElement]
    $mine = New-Object Windows.Automation.PropertyCondition $of::ProcessIdProperty, $devenv.Id
    foreach ($w in $of::RootElement.FindAll('Children', $mine)) {
        foreach ($name in $names) {
            $e = $w.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition $of::NameProperty, $name))
            if ($e) { try { $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); "      answered: $name" } catch { "      can't press ${name}: $_" } }
        }
    }
}
function Start-VisualStudio($solution) {
    $script:devenv = Start-Process "$vs\Common7\IDE\devenv.exe" "`"$solution`" /nosplash /log `"$Work\ActivityLog-$([IO.Path]::GetFileNameWithoutExtension($solution)).xml`"" -PassThru
    $script:dte = $null
    for ($k = 0; $k -lt 120 -and -not $script:dte; $k++) { Start-Sleep 1; Answer 'Skip and add accounts later.', 'Skip this for now.', 'Start Visual Studio'; try { $script:dte = [Runtime.InteropServices.Marshal]::GetActiveObject('VisualStudio.DTE.18.0') } catch { } }
    if (-not $script:dte) { Picture 'no-automation'; throw 'Visual Studio gives no automation object' }
    if (-not (Until 180 { $dte.Solution.IsOpen -and $dte.Solution.SolutionBuild.ActiveConfiguration })) { Picture 'no-solution'; throw 'the solution does not open' }
    T { $dte.MainWindow.WindowState = 1; $dte.MainWindow.Activate() } # maximized
}
function Stop-VisualStudio {
    try { T { $dte.Quit() } } catch { }
    if (-not $devenv.WaitForExit(30000)) { $devenv.Kill() }
}
function HasCommand { Until 180 { try { $dte.Commands.Item('FASTBuild.BuildSolution').IsAvailable } catch { $false } } }

"== installing"
$i = Start-Process "$vs\Common7\IDE\VSIXInstaller.exe" "/quiet /logFile:msfastbuild-vsix.log `"$Vsix`"" -Wait -PassThru
Copy-Item "$env:TEMP\msfastbuild-vsix.log" "$Work\vsix-install.txt" -ErrorAction Ignore
Check 'the installer' $i.ExitCode 0

"== building a solution"
Copy-Item "$PSScriptRoot\small" "$Work\small" -Recurse; Copy-Item "$PSScriptRoot\slow" "$Work\slow" -Recurse
Set-Location "$Work\small"
try {
    Start-VisualStudio "$Work\small\small.sln"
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
    Add-Type -ReferencedAssemblies "$vs\Common7\IDE\PublicAssemblies\Microsoft.VisualStudio.Interop.dll", netstandard -TypeDefinition 'public static class EL { public static object Get(object o) { return ((EnvDTE80.DTE2)o).ToolWindows.ErrorList; } }'
    $list = T { [EL]::Get($dte) }
    $errors = @(1..(T { $list.ErrorItems.Count }) | ForEach-Object { $n = $_; T { $list.ErrorItems.Item($n) } } | Where-Object { $_.Description -match 'notDeclared' })
    $errors | ForEach-Object { "      $($_.FileName) $($_.Line) $($_.Project) $($_.Description)" }
    Check 'the error list has it, once, with its place' (($errors | ForEach-Object { "$(Split-Path $_.FileName -Leaf) $($_.Line)" }) -join '; ') "other.cc $line"
    if ($errors) { T { $errors[0].Navigate() }; Check 'a double click goes there' (T { "$($dte.ActiveDocument.Name) $($dte.ActiveDocument.Selection.ActivePoint.Line)" }) "other.cc $line" }
    [IO.File]::WriteAllText("$pwd\other.cc", $code)

    "== one project"
    Clear-Panes
    T { $dte.Windows.Item('{3AE79031-E1BC-11D0-8F78-00A0C9110057}').Activate() }
    T { $dte.ToolWindows.SolutionExplorer.GetItem('small\app').Select(1) }
    Run 'FASTBuild.BuildProject'; Finish
    Check 'it builds' $result 'FASTBuild is done'
    Check 'and names the project' ((Pane 'FASTBuild') -match 'Building app, Release\|x64') $true

    "== FASTBuild before Visual Studio's own commands"
    T { $dte.Properties('FASTBuild', 'General').Item('BeforeVisualStudio').Value = $true }
    Add-Content other.cc '// edited'
    Clear-Panes; Run 'Build.BuildSolution'; Finish
    Check 'Build Solution' $result 'FASTBuild is done'
    "      $(Summary)"
    Check 'and Visual Studio after it' ((Summary) -match '0 succeeded, 0 failed, 2 up-to-date') $true
    Add-Content other.cc '// edited again'
    T { $dte.Solution.SolutionBuild.StartupProjects = 'app.vcxproj' }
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
    Start-VisualStudio "$Work\slow\slow.sln"
    $null = HasCommand
    Run 'FASTBuild.BuildSolution'
    $null = Until 120 { @(Get-ChildItem x64\Release\*.obj -ErrorAction Ignore).Count -ge 6 }
    Picture '5-running'
    Run 'FASTBuild.Cancel'; Finish 30
    Picture '6-cancelled'
    Check 'it stops' $result 'Cancelled'
    Check 'before it was done' (Test-Path x64\Release\slow.exe) $false
    Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
    Check 'and builds the rest later' $result 'FASTBuild is done'
    Check 'the program runs' (& .\x64\Release\slow.exe) 24
    Picture '7-slow'
} catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'stopped-here-2' }
finally { Stop-VisualStudio }

"== removing"
$i = Start-Process "$vs\Common7\IDE\VSIXInstaller.exe" "/quiet /uninstall:msfastbuild.rixnobis" -Wait -PassThru
Check 'the installer' $i.ExitCode 0
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
