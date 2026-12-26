# What people have set stays set when the extension is updated, and Visual Studio 2026 shows it on its own page for settings.
# update.ps1 -Old msfastbuild-0.1.0.vsix -New msfastbuild.vsix [-Work DIR]      Windows PowerShell, not pwsh.
param([Parameter(Mandatory)][string]$Old, [Parameter(Mandatory)][string]$New, [string]$Work = "$env:TEMP\msfastbuild-update")
$Vsix = $Old
. "$PSScriptRoot\ide.ps1"
$share = "$Work\share"; $null = New-Item -ItemType Directory $share -Force
$page = '3f5a1c86-0d4e-4b7b-9b0e-5c1b7e2d9a64'
function Values { 'Distribute', 'BrokeragePath', 'Cache', 'ShowWindow', 'Arguments' | ForEach-Object { $n = $_; "$n=$(T { [Ide]::Get($dte, $n) })" } }
function File { Get-Item "$env:LOCALAPPDATA\Microsoft\VisualStudio\$version.0_*\settings.json" -ErrorAction Ignore | Select-Object -First 1 }

Install-Extension
Copy-Item "$PSScriptRoot\small" "$Work\small" -Recurse; Set-Location "$Work\small"
try {
    "== 0.1.0, as somebody has set it"
    Start-VisualStudio "$pwd\small.sln"; Check 'the command is there' (HasCommand) $true; Stop-VisualStudio
    # As the page writes it: 0*System.String*True, below ApplicationPrivateSettings.
    $ide = "$vs\Common7\IDE"
    $resolve = [ResolveEventHandler] { param($from, $e) $n = "$(([Reflection.AssemblyName]$e.Name).Name).dll"; foreach ($d in 'PrivateAssemblies', 'PublicAssemblies', '.') { if (Test-Path "$ide\$d\$n") { return [Reflection.Assembly]::LoadFrom("$ide\$d\$n") } } }
    [AppDomain]::CurrentDomain.add_AssemblyResolve($resolve)
    $dll = Get-ChildItem $ide -Recurse -Filter 'Microsoft.VisualStudio.Settings.15.0.dll' | Select-Object -First 1
    "      $($dll.FullName)"
    Add-Type -Path $dll.FullName
    $manager = [Microsoft.VisualStudio.Settings.ExternalSettingsManager]::CreateForApplication("$vs\Common7\IDE\devenv.exe")
    $store = $manager.GetWritableSettingsStore([Microsoft.VisualStudio.Settings.SettingsScope]::UserSettings)
    $at = 'ApplicationPrivateSettings\msfastbuild\Extension\Options'
    $store.CreateCollection($at)
    foreach ($v in @{ Distribute = 'True'; BrokeragePath = $share; Cache = 'True' }.GetEnumerator()) { $store.SetString($at, $v.Key, "0*System.String*$($v.Value)") }
    $other = 'ApplicationPrivateSettings\Microsoft\VisualStudio'
    if ($store.CollectionExists($other)) { foreach ($n in $store.GetPropertyNames($other) | Select-Object -First 5) { "      for comparison: $n = $($store.GetString($other, $n))" } }
    $manager.Dispose()
    $set = "Distribute=True BrokeragePath=$share Cache=True ShowWindow=True Arguments="
    Start-VisualStudio "$pwd\small.sln"; $null = HasCommand
    Check 'it has them' (Values) $set
    Stop-VisualStudio

    "== the update"
    $Vsix = $New; Install-Extension
    foreach ($time in 'first', 'second') {
        Start-VisualStudio "$pwd\small.sln"; $null = HasCommand
        Check "the $time start has them" (Values) $set
        Clear-Panes; Run 'FASTBuild.BuildSolution'; Finish
        Check 'it builds' $result 'FASTBuild is done'
        Pane 'FASTBuild' | Set-Content "$Work\pane-$time.txt"
        Check 'with other machines, from that folder' ((Pane 'FASTBuild') -match [regex]::Escape($share)) $true
        if ($time -eq 'first') { Clear-Panes; Run 'Build.CleanSolution'; $null = Until 60 { (Pane 'Build') -match '=+ Clean: ' } }
        else { Check 'and with the cache' ((Pane 'FASTBuild') -match '<CACHE>') $true }
        if ($time -eq 'second') {
            # The dialog of Visual Studio 2022 holds everything up until it is closed.
            if ([int]$version -ge 18) { Run "Tools.Options $page"; Start-Sleep 15 }
            Picture 'options'
        }
        Stop-VisualStudio
    }

    if ([int]$version -ge 18) {
        "== the settings of Visual Studio 2026"
        $file = File
        Check 'they are in its file' (Test-Path "$file") $true
        Copy-Item $file "$Work\settings.json.txt"
        $text = [IO.File]::ReadAllText($file)
        Check 'the cache too' ($text -match '"msfastbuild\.general\.cache":\s*true') $true
        [IO.File]::WriteAllText($file, ($text -replace '("msfastbuild\.general\.cache":\s*)true', '$1false'))
        Start-VisualStudio "$pwd\small.sln"; $null = HasCommand
        $set = $set.Replace('Cache=True', 'Cache=False')
        Check 'what is changed there counts' (Values) $set
        Stop-VisualStudio
        Check 'it is still there' ([IO.File]::ReadAllText($file) -match '"msfastbuild\.general\.cache":\s*true') $false
        Start-VisualStudio "$pwd\small.sln"; $null = HasCommand
        [IO.File]::WriteAllText($file, ([IO.File]::ReadAllText($file) -replace '("msfastbuild\.general\.distribute":\s*)true', '$1false'))
        $set = $set.Replace('Distribute=True', 'Distribute=False')
        $null = Until 60 { (Values) -join ' ' -eq $set }
        Check 'a change counts at once' (Values) $set
        Stop-VisualStudio
    }
} catch { "FAIL  $_ $($_.ScriptStackTrace)"; $script:failed++; Picture 'stopped-here'; try { Pane 'FASTBuild' } catch { }; Stop-VisualStudio }
Remove-Extension
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
