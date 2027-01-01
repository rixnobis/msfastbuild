# Visual Studio through its automation object, for extension.ps1 and extension-large.ps1. Wants $Vsix and $Work.
$ErrorActionPreference = 'Stop'
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
$version = (& "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationVersion) -replace '\..*'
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
# Visual Studio may be reading the file.
function Edit($file, $text) {
    for ($k = 0; ; $k++) { try { Add-Content $file $text; return } catch { if ($k -gt 20) { throw }; Start-Sleep -Milliseconds 500 } }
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
    public static string Panes(object Dte) {
        var Names = new List<string>();
        foreach (EnvDTE.OutputWindowPane P in ((DTE2)Dte).ToolWindows.OutputWindow.OutputWindowPanes) Names.Add(P.Name);
        return string.Join(", ", Names);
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
    public static object Get(object Dte, string Name) { return ((DTE2)Dte).get_Properties("FASTBuild", "General").Item(Name).Value; }
    public static void Option(object Dte, string Name, object Value) { ((DTE2)Dte).get_Properties("FASTBuild", "General").Item(Name).Value = Value; }
    public static string Configure(object Dte, string Name, string Platform) {
        foreach (SolutionConfiguration2 C in ((DTE2)Dte).Solution.SolutionBuild.SolutionConfigurations)
            if (C.Name == Name && C.PlatformName == Platform) C.Activate();
        var Now = (SolutionConfiguration2)((DTE2)Dte).Solution.SolutionBuild.ActiveConfiguration;
        return Now.Name + "|" + Now.PlatformName;
    }
    // The window comes some time after the solution.
    public static bool Maximize(object Dte) {
        EnvDTE.Window W = ((DTE2)Dte).MainWindow;
        if (W == null) return false;
        W.WindowState = EnvDTE.vsWindowState.vsWindowStateMaximize;
        W.Activate();
        return true;
    }
    public static void StartWith(object Dte, string Project) { ((DTE2)Dte).Solution.SolutionBuild.StartupProjects = Project; }
    public static void Open(object Dte, int Number) { ((DTE2)Dte).ToolWindows.ErrorList.ErrorItems.Item(Number).Navigate(); }
}
'@
# It fails when the text grows while it is read.
function Pane($name) { for ($k = 0; ; $k++) { try { return T { [Ide]::Pane($dte, $name) } } catch { if ($k -gt 40 -or "$_" -notmatch '80004005') { throw }; Start-Sleep -Milliseconds 250 } } }
function Clear-Panes { T { [Ide]::Clear($dte) } }
function Run($command) { T { $dte.ExecuteCommand($command) } }
# How our build ended, once Visual Studio's own is over too. With a picture every so many seconds, when asked for.
function Finish($seconds = 240, $every = 0) {
    $t = [Diagnostics.Stopwatch]::StartNew(); $script:result = 'no end'; $pictures = 0
    while ($t.Elapsed.TotalSeconds -lt $seconds) {
        if ((Pane 'FASTBuild') -match '(?m)^(FASTBuild is done|Build failed|Cancelled|msfastbuild ended|FASTBuild could not be used)') { $script:result = $Matches[1]; break }
        if ($every -and $t.Elapsed.TotalSeconds -gt ($pictures + 1) * $every) { $pictures++; Picture ('running-{0:00}' -f $pictures) }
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
            # The button's text may come up before the button.
            foreach ($e in $w.FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition $of::NameProperty, $name))) { try { $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); "      answered: $name"; break } catch { } }
        }
    }
}
# What is written anywhere in Visual Studio's windows and begins like this.
function Written($begin) {
    $of = [Windows.Automation.AutomationElement]
    $mine = New-Object Windows.Automation.PropertyCondition $of::ProcessIdProperty, $devenv.Id
    $text = New-Object Windows.Automation.PropertyCondition $of::ControlTypeProperty, ([Windows.Automation.ControlType]::Text)
    foreach ($w in $of::RootElement.FindAll('Children', $mine)) { foreach ($e in $w.FindAll('Descendants', $text)) { if ("$($e.Current.Name)".StartsWith($begin)) { return $e.Current.Name } } }
    ''
}
# Whether that comes up. The window may change while it is read.
function Says($begin) { Until 60 { try { (Written $begin) -ne '' } catch { $false } } }
# A folder has no configuration to wait for.
function Start-VisualStudio($solution, [switch]$folder) {
    $script:devenv = Start-Process "$vs\Common7\IDE\devenv.exe" "`"$solution`" /nosplash /log `"$Work\ActivityLog-$([IO.Path]::GetFileNameWithoutExtension($solution)).xml`"" -PassThru
    $script:dte = $null
    for ($k = 0; $k -lt 120 -and -not $script:dte; $k++) { Start-Sleep 1; Answer 'Skip and add accounts later.', 'Skip this for now.', 'Start Visual Studio'; try { $script:dte = [Runtime.InteropServices.Marshal]::GetActiveObject("VisualStudio.DTE.$version.0") } catch { } }
    if (-not $script:dte) { Picture 'no-automation'; throw 'Visual Studio gives no automation object' }
    if (-not (Until 180 { $dte.Solution.IsOpen -and ($folder -or $dte.Solution.SolutionBuild.ActiveConfiguration) })) { Picture 'no-solution'; throw 'the solution does not open' }
    $large = Until 60 { [Ide]::Maximize($dte) }
    if (-not $large) { '      no main window after a minute' }
}
function Stop-VisualStudio {
    try { T { $dte.Quit() } } catch { }
    if (-not $devenv.WaitForExit(30000)) { $devenv.Kill() }
}
function HasCommand($seconds = 600) { Until $seconds { try { $dte.Commands.Item('FASTBuild.BuildSolution').IsAvailable } catch { $false } } }

function Install-Extension {
    "== installing"
    $i = Start-Process "$vs\Common7\IDE\VSIXInstaller.exe" "/quiet /logFile:msfastbuild-vsix.log `"$Vsix`"" -Wait -PassThru
    Copy-Item "$env:TEMP\msfastbuild-vsix.log" "$Work\vsix-install.txt" -ErrorAction Ignore
    Check 'the installer' $i.ExitCode 0
}
function Remove-Extension {
    "== removing"
    $i = Start-Process "$vs\Common7\IDE\VSIXInstaller.exe" "/quiet /uninstall:msfastbuild.rixnobis" -Wait -PassThru
    Check 'the installer' $i.ExitCode 0
}
