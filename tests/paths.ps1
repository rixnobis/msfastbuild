# Builds a small solution in folders with unusual names, and once with unusual names inside. MSBuild must have nothing left to do.
# paths.ps1 -Tool msfastbuild.exe -FBuild FBuild.exe [-Work DIR] [-Only PATTERN]
param([Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [string]$Work = "$env:TEMP\msfastbuild-paths", [string]$Only = '*')
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
$msbuild = "$vs\MSBuild\Current\Bin\amd64\MSBuild.exe"
$devenv = "$vs\Common7\IDE\devenv.com"
$script:failed = 0; $script:number = 0
# What a console has in much of Europe, and nobody's ANSI code page.
[Console]::OutputEncoding = [Text.Encoding]::GetEncoding(850)
New-Item -ItemType Directory "$Work\logs" -Force | Out-Null

function Check($what, $is, $want) {
    if ("$is" -eq "$want") { "ok    $what" } else { "FAIL  $what`n        is:   $is`n        want: $want"; $script:failed++ }
}
# Runs a command and names the outputs it wrote. Brackets are wildcards for most of PowerShell, so .NET does the looking.
function Written($name, $block) {
    $script:number++
    $script:log = "$Work\logs\{0:000}-$name.log" -f $script:number
    $start = [DateTime]::UtcNow; Start-Sleep -Milliseconds 100
    & $block 2>&1 | Out-File -LiteralPath $script:log
    $rc = $LASTEXITCODE
    $names = [IO.Directory]::GetFiles($pwd.ProviderPath, '*', 'AllDirectories') | Where-Object { $_ -match '\.(obj|res|lib|exe)$' -and [IO.File]::GetLastWriteTimeUtc($_) -ge $start } | ForEach-Object { [IO.Path]::GetFileName($_) } | Sort-Object
    if ($rc -ne 0) { Get-Content -LiteralPath $script:log -Tail 30 | Out-Host }
    return "rc=$rc $($names -join ' ')".Trim()
}
function Lines($pattern) { @(Get-Content -LiteralPath $script:log | Where-Object { $_ -match $pattern }) }
function Fresh($dir) {
    Set-Location $env:TEMP
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    foreach ($file in [IO.Directory]::GetFiles("$PSScriptRoot\small")) { [IO.File]::Copy($file, "$dir\$([IO.Path]::GetFileName($file))") }
    Set-Location -LiteralPath $dir
}
function Edit($file) { [IO.File]::AppendAllText("$($pwd.ProviderPath)\$file", "// edited`r`n") }
function VisualStudio($name, $solution) { Written $name { & $devenv $solution /build 'Release|x64' } }

$first = 'rc=0 a.obj app.exe app.res b.obj biglibraryname1234.lib main.obj other.obj'
$dirs = 'with space', 'My Microsoft Visual Studio projects', 'R&D', "it's", 'a, b', 'a;b', '[a] (b)', '50% x', '%1 %2', 'a$b $c', 'x^y', 'p=q', '#1!', '@{a}', '+-~', 'dots.in.it', "`u{c9}t`u{e9} `u{fc}`u{df}", "`u{65e5}`u{672c} `u{17c}"
# FASTBuild puts names in place of %1, and doesn't know letters from other code pages; ninja does, MSBuild's tracker doesn't.
# ninja takes headers in the second one for Visual Studio's own.
$notFor = @{ '%1 %2' = 'bff'; $dirs[1] = 'ninja'; $dirs[-1] = '*' }
foreach ($dir in $dirs | Where-Object { $_ -like $Only }) {
    Fresh "$Work\msbuild\$dir"
    $alone = Written 'msbuild' { & $msbuild small.sln /m /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }
    foreach ($mode in 'small.bff', 'small.ninja') {
        "== $dir, $mode"
        if ($alone -ne $first) { "      MSBuild itself: $alone"; continue }
        Fresh "$Work\$mode\$dir"
        $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
        Check 'first build' (Written 'first' { & $Tool @flags }) $first
        if ($mode -like "*.$($notFor[$dir])") { Check 'MSBuild builds this' ((Lines '^MSBuild builds alone|^Left to MSBuild').Count -gt 0) $true }
        else { Check 'nothing left to MSBuild' (Lines '^MSBuild builds alone|^Left to MSBuild|^\s+building (?!.*app\.res)' | Select-Object -First 5) '' }
        Check 'the program runs' (& .\x64\Release\app.exe) 7
        Check 'nothing left for Visual Studio' (VisualStudio 'devenv' 'small.sln') 'rc=0'
        Edit 'other.cc'; Edit 'common.h'
        Check 'after an edit' ((Written 'edited' { & $Tool @flags }) -match 'other\.obj') $true
        Check 'nothing left for Visual Studio' (VisualStudio 'devenv2' 'small.sln') 'rc=0'
        Check 'nothing to do' (Written 'nothing' { & $Tool @flags }) 'rc=0'
    }
}

# Names inside the solution: projects with dots in folders of the solution, and sources.
foreach ($solution in 'in ner.sln', 'in ner.slnx') {
    foreach ($mode in 'build.bff', 'build.ninja') {
        if ("$solution" -notlike $Only) { continue }
        "== $solution, $mode"
        Fresh "$Work\names-$mode-$([IO.Path]::GetExtension($solution))"
        $null = mkdir 'the app', 'libs.and, more'
        Move-Item a.cc, b.cc, common.h, 'only a.h' 'libs.and, more'
        Move-Item main.cc, other.cc, app.rc 'the app'
        Move-Item biglibraryname1234.vcxproj 'libs.and, more\big.lib (1).vcxproj'
        Move-Item app.vcxproj 'the app\my.app.vcxproj'
        Rename-Item 'the app\other.cc' 'o ther.x+y.cc'
        $app = 'the app\my.app.vcxproj'
        (Get-Content $app -Raw).Replace('other.cc', 'o ther.x+y.cc').Replace('biglibraryname1234.vcxproj', '..\libs.and, more\big.lib (1).vcxproj') | Set-Content $app -NoNewline
        Copy-Item 'libs.and, more\common.h' 'the app'
        if ($solution -like '*.slnx') {
            Remove-Item small.sln
            Set-Content -LiteralPath $solution ('<Solution><Configurations><Platform Name="x64" /><BuildType Name="Release" /></Configurations>' +
                '<Folder Name="/The.Folder/"><Project Path="libs.and, more/big.lib (1).vcxproj" Id="8d0f6a10-1111-4a5b-9c11-000000000001" /></Folder>' +
                '<Project Path="the app/my.app.vcxproj" Id="8d0f6a10-1111-4a5b-9c11-000000000002" /></Solution>')
        } else {
            Remove-Item small.sln
            $c = '{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}'; $id = '{8D0F6A10-1111-4A5B-9C11-00000000000'
            Set-Content -LiteralPath $solution @"
Microsoft Visual Studio Solution File, Format Version 12.00
Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "The.Folder", "The.Folder", "${id}9}"
EndProject
Project("$c") = "big.lib (1)", "libs.and, more\big.lib (1).vcxproj", "${id}1}"
EndProject
Project("$c") = "my.app", "the app\my.app.vcxproj", "${id}2}"
EndProject
Global
	GlobalSection(SolutionConfigurationPlatforms) = preSolution
		Release|x64 = Release|x64
	EndGlobalSection
	GlobalSection(ProjectConfigurationPlatforms) = postSolution
		${id}1}.Release|x64.ActiveCfg = Release|x64
		${id}1}.Release|x64.Build.0 = Release|x64
		${id}2}.Release|x64.ActiveCfg = Release|x64
		${id}2}.Release|x64.Build.0 = Release|x64
	EndGlobalSection
	GlobalSection(NestedProjects) = preSolution
		${id}1} = ${id}9}
	EndGlobalSection
EndGlobal
"@
        }
        $flags = '-s', $solution, '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
        Check 'the library by itself' (Written 'one' { & $Tool @flags -p 'libs.and, more\big.lib (1).vcxproj' }) 'rc=0 a.obj b.obj big.lib (1).lib'
        Check 'then the rest' (Written 'rest' { & $Tool @flags }) 'rc=0 app.res main.obj my.app.exe o ther.x+y.obj'
        Check 'nothing left to MSBuild' (Lines '^MSBuild builds alone|^Left to MSBuild|^\s+building (?!.*app\.res)' | Select-Object -First 5) ''
        Check 'the program runs' (& .\x64\Release\my.app.exe) 7
        Check 'nothing left for Visual Studio' (VisualStudio 'devenv' $solution) 'rc=0'
        Edit 'the app\o ther.x+y.cc'
        Check 'an edit in one project' (Written 'edited' { & $Tool @flags -p $app }) 'rc=0 my.app.exe o ther.x+y.obj'
        Check 'nothing left for Visual Studio' (VisualStudio 'devenv2' $solution) 'rc=0'
    }
}
# The same sources in two folders share a cache under a drive letter. The space puts quotes around options.
if ('drive letter' -like $Only) {
    '== drive letter'
    $env:FASTBUILD_CACHE_PATH = "$Work\cache"
    if (Test-Path $env:FASTBUILD_CACHE_PATH) { Remove-Item $env:FASTBUILD_CACHE_PATH -Recurse -Force }
    foreach ($dir in 'one', 'the other') {
        Fresh "$Work\drive\$dir"
        $null = mkdir .git
        Set-Content Directory.Build.targets '<Project><ItemDefinitionGroup><ClCompile><AdditionalIncludeDirectories>$(SolutionDir);$(SolutionDir)more;%(AdditionalIncludeDirectories)</AdditionalIncludeDirectories></ClCompile></ItemDefinitionGroup></Project>'
        Check "in '$dir'" (Written 'drive' { & $Tool -s small.sln -c Release -f x64 -b $FBuild -z -d R '-a-cache -summary' }) $first
        Check 'from the cache' ((Lines '^ - Hits') -replace '^ - Hits\s+: (\d+) .*', '$1') $(if ($dir -eq 'one') { 0 } else { 4 })
        Check 'the program runs' (& .\x64\Release\app.exe) 7
        Check 'nothing left for Visual Studio' (VisualStudio 'devenv' 'small.sln') 'rc=0'
        subst R: /d
    }
}
Set-Location $PSScriptRoot
if ($script:failed) { "$script:failed failed"; exit 1 }
'all passed'
