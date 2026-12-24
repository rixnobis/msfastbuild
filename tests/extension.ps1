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
# PowerShell alone can't use these objects of Visual Studio's.
$interop = "$vs\Common7\IDE\PublicAssemblies\Microsoft.VisualStudio.Interop.dll"
Add-Type -Path $interop
Add-Type -ReferencedAssemblies $interop, netstandard -TypeDefinition @'
using System.Collections.Generic;
using EnvDTE80;
public static class Ide {
    public static string Pane(object Dte, string Name) {
        foreach (EnvDTE.OutputWindowPane P in ((DTE2)Dte).ToolWindows.OutputWindow.OutputWindowPanes)
            if (P.Name == Name) return P.TextDocument.StartPoint.CreateEditPoint().GetText(P.TextDocument.EndPoint);
        return "";
    }
    public static void Clear(object Dte) {
        foreach (EnvDTE.OutputWindowPane P in ((DTE2)Dte).ToolWindows.OutputWindow.OutputWindowPanes)
            if (P.Name == "Build" || P.Name == "FASTBuild") P.Clear();
    }
    public static string[] Errors(object Dte) {
        var Result = new List<string>();
        ErrorItems E = ((DTE2)Dte).ToolWindows.ErrorList.ErrorItems;
        for (int I = 1; I <= E.Count; I++) Result.Add(System.IO.Path.GetFileName(E.Item(I).FileName) + " " + E.Item(I).Line + " " + E.Item(I).Description);
        return Result.ToArray();
    }
    public static void Select(object Dte, string Path) {
        var D = (DTE2)Dte;
        D.Windows.Item("{3AE79031-E1BC-11D0-8F78-00A0C9110057}").Activate();
        D.ToolWindows.SolutionExplorer.GetItem(Path).Select(EnvDTE.vsUISelectionType.vsUISelectionTypeSelect);
    }
    public static void Option(object Dte, string Name, object Value) { ((DTE2)Dte).get_Properties("FASTBuild", "General").Item(Name).Value = Value; }
    public static void StartWith(object Dte, string Project) { ((DTE2)Dte).Solution.SolutionBuild.StartupProjects = Project; }
    public static void Open(object Dte, int Number) { ((DTE2)Dte).ToolWindows.ErrorList.ErrorItems.Item(Number).Navigate(); }
}
'@
function Pane($name) { T { [Ide]::Pane($dte, $name) } }
function Clear-Panes { T { [Ide]::Clear($dte) } }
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
    $errors = @(T { [Ide]::Errors($dte) })
    $errors | ForEach-Object { "      $_" }
    $about = @($errors | Where-Object { $_ -match 'notDeclared' })
    Check 'the error list has it, once, with its place' (($about -replace '^(\S+ \d+).*', '$1') -join '; ') "other.cc $line"
    if ($about) { T { [Ide]::Open($dte, 1 + [Array]::IndexOf($errors, $about[0])) }; Check 'a double click goes there' (T { "$($dte.ActiveDocument.Name) $($dte.ActiveDocument.Selection.ActivePoint.Line)" }) "other.cc $line" }
    [IO.File]::WriteAllText("$pwd\other.cc", $code)

    "== one project"
    Clear-Panes
    T { [Ide]::Select($dte, 'small\app') }
    Run 'FASTBuild.BuildProject'; Finish
    Check 'it builds' $result 'FASTBuild is done'
    Check 'and names the project' ((Pane 'FASTBuild') -match 'Building app, Release\|x64') $true

    "== FASTBuild before Visual Studio's own commands"
    T { [Ide]::Option($dte, 'BeforeVisualStudio', $true) }
    Add-Content other.cc '// edited'
    Clear-Panes; Run 'Build.BuildSolution'; Finish
    Check 'Build Solution' $result 'FASTBuild is done'
    "      $(Summary)"
    Check 'and Visual Studio after it' ((Summary) -match '0 succeeded, 0 failed, 2 up-to-date') $true
    Add-Content other.cc '// edited again'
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
