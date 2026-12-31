# Builds the test solutions with MSBuild alone and with msfastbuild, and compares what an edit rebuilds.
# run.ps1 -Tool msfastbuild.exe -FBuild FBuild.exe [-Work DIR] [-Part edits|others]
param([Parameter(Mandatory)][string]$Tool, [Parameter(Mandatory)][string]$FBuild, [string]$Work = "$env:TEMP\msfastbuild-tests", [string]$Part)
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property installationPath
$msbuild = "$vs\MSBuild\Current\Bin\amd64\MSBuild.exe"
$devenv = "$vs\Common7\IDE\devenv.com"
$script:failed = 0

function Check($what, $is, $want) {
    if ("$is" -eq "$want") { "ok    $what" } else { "FAIL  $what`n        is:   $is`n        want: $want"; $script:failed++ }
}
# Runs a command and names the outputs it wrote.
function Written($log, $block) {
    $start = [DateTime]::UtcNow; Start-Sleep -Milliseconds 100
    & $block > "$log.log" 2>&1
    $rc = $LASTEXITCODE
    $names = Get-ChildItem . -Recurse -File -Include *.obj, *.res, *.lib, *.exe, *.dll, *.pch | Where-Object LastWriteTimeUtc -ge $start | ForEach-Object Name | Sort-Object
    if ($rc -ne 0) { Get-Content "$log.log" -Tail 60 | Out-Host }
    return "rc=$rc $($names -join ' ')".Trim()
}
function Fresh($solution, $dir) {
    Set-Location $env:TEMP
    if (Test-Path "$Work\$dir") { Remove-Item "$Work\$dir" -Recurse -Force }
    New-Item -ItemType Directory $Work -Force | Out-Null
    Copy-Item "$PSScriptRoot\$solution" "$Work\$dir" -Recurse
    Set-Location "$Work\$dir"
}
function UpToDate($log) { Select-String '(\d+) up-to-date' "$log.log" | ForEach-Object { $_.Matches[0].Groups[1].Value } }
function VisualStudio($log) { Written $log { & $devenv "$solution.sln" /build "$config|x64" } }

$cases = @(
    @{ solution = 'small'; config = 'Release'; run = 'x64\Release\app.exe'; prints = '7'; edits = 'only a.h', 'other.cc', 'common.h' }
    @{ solution = 'small'; config = 'Release'; clang = 'app.vcxproj'; run = 'x64\Release\app.exe'; prints = '7'; edits = 'only a.h', 'other.cc', 'common.h' }
    @{ solution = 'mixed'; config = 'Release'; run = 'x64\Release\modules.exe', 'x64\Release\managed.exe', 'x64\Release\idl.exe'; prints = '12 1 managed 2 idl 8d0f6a10'; edits = 'shapes.ixx', 'modules.cc', 'plain2.cc', 'managed.cc', 'thing.idl' }
    @{ solution = 'hard'; config = 'Release'; run = 'out\Release\copied.exe', 'out\Release\app2.exe'; prints = 'hello there 42 43 7 5 8 9 1 1 2 app2 7'; edits = 'gen.in', 'onlyp2.h', 'inpch.h', 'sub\same.cc', 'dll.cc', 'add.asm', 'plain.c' }
    @{ solution = 'hard'; config = 'Debug'; run = 'out\Debug\copied.exe', 'out\Debug\app2.exe'; prints = 'hello there 42 43 7 5 8 9 1 1 2 app2 7'; edits = 'gen.in', 'onlyp2.h', 'sub\same.cc' }
)
if ($Part -eq 'others') { $cases = @() }
function End-Tests {
    Set-Location $PSScriptRoot
    if ($script:failed) { "$script:failed failed"; exit 1 }
    'all passed'
}
foreach ($case in $cases) {
    $solution = $case.solution; $config = $case.config; $want = @{}; $kind = "$config$(if ($case.clang) { '-clang' })"
    function Start-Case($dir) {
        Fresh $solution "$solution-$kind-$dir"
        if ($case.clang) { (Get-Content $case.clang -Raw).Replace('$(DefaultPlatformToolset)', 'ClangCL') | Set-Content $case.clang -NoNewline }
    }
    Start-Case 'msbuild'
    $want.first = Written 'first' { & $msbuild "$solution.sln" /m /nologo /nr:false "/p:Configuration=$config" /p:Platform=x64 }
    $null = VisualStudio 'settle'; $null = VisualStudio 'settled'
    $want.current = UpToDate 'settled'
    foreach ($edit in $case.edits) { Add-Content $edit $(if ($edit -like '*.asm') { '; edited' } else { '// edited' }); $want[$edit] = VisualStudio 'edit' }

    function Touch-Projects { Get-ChildItem *.vcxproj | ForEach-Object { $_.LastWriteTimeUtc = [DateTime]::UtcNow } }
    Touch-Projects; $want.touched = VisualStudio 'touched'
    function Cleaned {
        & $devenv "$solution.sln" /clean "$config|x64" | Out-Null
        (Get-ChildItem . -Recurse -File -Include *.obj, *.res, *.lib, *.exp, *.exe, *.dll, *.pch, *.pdb, *.idb, *.ilk, *.manifest, *.ifc, *.winmd, *.tlb | ForEach-Object { $_.FullName.Substring("$pwd\".Length) } | Where-Object { $_ -notlike '*.calls\*' } | Sort-Object) -join ' '
    }
    $want.cleaned = Cleaned
    "      Clean leaves: $($want.cleaned)"

    foreach ($mode in 'plain', '-z', 'ninja') {
        "== $solution $kind $mode"
        Start-Case ($mode -replace '-')
        $flags = @('-s', "$solution.sln", '-c', $config, '-f', 'x64', '-b', $FBuild, '-a-summary')
        $flags += switch ($mode) { 'ninja' { '-o', "$solution.ninja" } '-z' { '-z', '-o', "$solution.bff" } }
        Check 'first build makes everything' (Written 'first' { & $Tool @flags }) $want.first
        Select-String '^MSBuild asked|^Left to MSBuild|^MSBuild (links|builds) |  building .*: ' first.log | ForEach-Object { "      $($_.Line.Trim())" }
        Check 'the programs run' (($case.run | ForEach-Object { if (Test-Path $_) { & $_ } else { "no $_" } }) -join ' ') $case.prints
        Check 'MSBuild has nothing to do' (Written 'msbuild' { & $msbuild "$solution.sln" /nologo /nr:false "/p:Configuration=$config" /p:Platform=x64 }) 'rc=0'
        Check 'Visual Studio has nothing to do' (VisualStudio 'devenv') 'rc=0'
        Check 'and knows it without asking MSBuild' (UpToDate 'devenv') $want.current
        foreach ($edit in $case.edits) { Add-Content $edit $(if ($edit -like '*.asm') { '; edited' } else { '// edited' }); Check "edited $edit" (VisualStudio 'edit') $want[$edit] }
        Add-Content $case.edits[1] '// edited again'
        Check 'msfastbuild once more' ((Written 'again' { & $Tool @flags }) -replace ' .*') 'rc=0'
        Check 'then nothing in Visual Studio' (VisualStudio 'devenv2') 'rc=0'
        foreach ($edit in $case.edits) {
            Add-Content $edit $(if ($edit -like '*.asm') { '; and again' } else { '// and again' })
            Check "msfastbuild after an edit of $edit" ((Written 'again' { & $Tool @flags }) -replace ' .*') 'rc=0'
            Check '  then nothing in Visual Studio' (VisualStudio 'devenv3') 'rc=0'
        }
        $null = Written 'settle' { & $Tool @flags } # What MSBuild made of its own files last time is linked by FASTBuild now.
        Check 'msfastbuild with nothing to do' (Written 'nothing' { & $Tool @flags }) 'rc=0'
        Check 'and without asking for the command lines again' @(Select-String '^Asking MSBuild' nothing.log).Count 0
        Touch-Projects
        Check 'asking again builds nothing new' (Written 'touched' { & $Tool @flags }) $want.touched
        Check 'it did ask' @(Select-String '^Asking MSBuild' touched.log).Count 1
        Check 'and got the same answer' (Select-String '^MSBuild asked' touched.log).Line (Select-String '^MSBuild asked' first.log).Line
        Check 'Clean leaves what it always leaves' (Cleaned) $want.cleaned
        Check 'then everything is built again' (Written 'cleaned' { & $Tool @flags }) $want.first
        Check 'and runs' (($case.run | ForEach-Object { if (Test-Path $_) { & $_ } else { "no $_" } }) -join ' ') $case.prints
    }
}

if ($Part -eq 'edits') { End-Tests; exit }

# One project of a solution, with what it needs.
foreach ($project in 'app2', 'asm') {
    $solution = 'hard'; $config = 'Release'
    Fresh $solution "$solution-one-$project-msbuild"
    $first = Written 'first' { & $msbuild hard.sln "/t:$project" /m /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }
    $all = Written 'all' { & $msbuild hard.sln /m /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }
    foreach ($mode in 'hard.bff', 'hard.ninja') {
        "== only $project, $mode"
        Fresh $solution "$solution-one-$project-$mode"
        $flags = '-s', 'hard.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
        # add.asm belongs to the custom steps, and those run for the whole solution while MSBuild is asked.
        Check 'the project and what it needs' ((Written 'first' { & $Tool @flags -p "$project.vcxproj" }) -replace ' add\.obj') ($first -replace ' add\.obj')
        Select-String '^MSBuild asked|^Left to MSBuild|  building .*: ' first.log | ForEach-Object { "      $($_.Line.Trim())" }
        Check 'then the rest of the solution' ((Written 'all' { & $Tool @flags }) -replace ' add\.obj') ($all -replace ' add\.obj')
        Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    }
}

# Edits that change what a build depends on, and not only when.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== dependencies, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-dependencies-$mode"
    # The library is only named in the source, an option comes from the environment, and a header is found through a relative "include directory".
    (Get-Content app.vcxproj -Raw).Replace('</Project></ProjectReference>', '</Project><LinkLibraryDependencies>false</LinkLibraryDependencies></ProjectReference>').Replace('<Link>', '<Link><AdditionalLibraryDirectories>$(OutDir)</AdditionalLibraryDirectories>').Replace('NDEBUG;', 'NDEBUG;$(MSFB_TEST);').Replace('<OutDir>', '<IncludePath>more;$(IncludePath)</IncludePath><OutDir>') | Set-Content app.vcxproj -NoNewline
    Add-Content main.cc '#pragma comment(lib, "biglibraryname1234")'
    # With /GL the name of the library is somewhere else in the object.
    if ($mode -like '*.ninja') { (Get-Content app.vcxproj -Raw).Replace('<MultiProcessorCompilation>', '<WholeProgramOptimization>true</WholeProgramOptimization><MultiProcessorCompilation>') | Set-Content app.vcxproj -NoNewline }
    $null = mkdir more; Set-Content more\inmore.h '// found'
    Set-Content other.cc "#include <inmore.h>`n#ifndef O`n#define O 4`n#endif`nint o() { return O; }"
    Set-Content app.h '// nothing'; Set-Content app.rc "#include `"app.h`"`r`n1 RCDATA { `"hello`" }"
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
    Check 'the program runs' (& .\x64\Release\app.exe) 7
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'

    Set-Content new.h '// nothing'; Add-Content other.cc '#include "new.h"'
    $null = Written 'include' { & $Tool @flags }
    Check 'a new #include: nothing left for Visual Studio' (VisualStudio 'include2') 'rc=0'
    Add-Content new.h '// edited'
    Check 'then the new header is edited' (VisualStudio 'include3') 'rc=0 app.exe other.obj'
    # Gone and back again: what msfastbuild finds is what it found the last time, but Visual Studio has seen something else since.
    $with = Get-Content other.cc -Raw
    Set-Content other.cc $with.Replace('#include "new.h"', '') -NoNewline
    Check 'without the #include' (VisualStudio 'include4') 'rc=0 app.exe other.obj'
    Set-Content other.cc $with -NoNewline
    $null = Written 'include5' { & $Tool @flags }
    Check 'with it again: nothing left for Visual Studio' (VisualStudio 'include6') 'rc=0'
    Add-Content new.h '// edited again'
    Check 'and the header is edited again' (VisualStudio 'include7') 'rc=0 app.exe other.obj'

    (Get-Content a.cc -Raw).Replace('return A', 'return 1+A') | Set-Content a.cc
    $null = Written 'library' { & $Tool @flags }
    Check 'the library only the source names' (& .\x64\Release\app.exe) 8
    Check 'nothing left for Visual Studio' (VisualStudio 'library2') 'rc=0'
    (Get-Content a.cc -Raw).Replace('return 1+A', 'return 2+A') | Set-Content a.cc
    $null = VisualStudio 'library3'
    Check 'Visual Studio knows about the library too' (& .\x64\Release\app.exe) 9

    Add-Content app.h '// edited'
    $null = Written 'resource' { & $Tool @flags }
    Check 'a header of the resources: nothing left for Visual Studio' (VisualStudio 'resource2') 'rc=0'

    $env:MSFB_TEST = 'O=5'
    $null = Written 'option' { & $Tool @flags }
    Check 'an option from the environment' (& .\x64\Release\app.exe) 10
    $null = Written 'option2' { & $Tool @flags }
    Check 'and it stays' (& .\x64\Release\app.exe) 10
    Check 'nothing left for Visual Studio' (VisualStudio 'option3') 'rc=0'
    Remove-Item Env:MSFB_TEST
}

# A precompiled header that no source names, only the project.
foreach ($mode in 'hard.bff', 'hard.ninja') {
    "== precompiled header by /FI, $mode"
    $solution = 'hard'; $config = 'Release'
    Fresh $solution "hard-forced-$mode"
    (Get-Content pch.vcxproj -Raw).Replace('<PrecompiledHeaderFile>', '<ForcedIncludeFiles>pch.h</ForcedIncludeFiles><PrecompiledHeaderFile>').Replace('NotUsing</PrecompiledHeader>', 'NotUsing</PrecompiledHeader><ForcedIncludeFiles></ForcedIncludeFiles>') | Set-Content pch.vcxproj -NoNewline
    foreach ($file in 'pch.cc', 'p1.cc', 'p2.cc') { (Get-Content $file -Raw).Replace('#include "pch.h"', '') | Set-Content $file -NoNewline }
    $flags = '-s', 'hard.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*\.res)|^Left to' first.log).Count 0
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    $good = Get-Content pch.h -Raw; Add-Content pch.h 'mistake'
    & $Tool @flags *> mistake.log
    Check 'a mistake in the header' ($LASTEXITCODE -ne 0) $true
    Set-Content pch.h $good -NoNewline
    Check 'and without it' ((Written 'good' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv2') 'rc=0'
}

# A header that is written by a pre-build event, at every build and when the project hasn't changed.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== pre-build event, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-event-$mode"
    (Get-Content app.vcxproj -Raw).Replace('<Link>', '<PreBuildEvent><Command>copy /y "$(SolutionDir)version.txt" "$(ProjectDir)version.h" &amp;&amp; echo $(SolutionName) $(Configuration)&gt;&gt;"$(ProjectDir)events.txt"</Command></PreBuildEvent><Link>') | Set-Content app.vcxproj -NoNewline
    Set-Content version.txt '#define O 4'; Set-Content other.cc "#include `"version.h`"`nint o() { return O; }"
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
    Check 'the program runs' (& .\x64\Release\app.exe) 7
    Check 'the event ran once' ((Get-Content events.txt) -join ',') 'small Release'
    Set-Content version.txt '#define O 5'
    Check 'what it writes has changed' (Written 'second' { & $Tool @flags }) 'rc=0 app.exe other.obj'
    Check 'without asking for the command lines' @(Select-String '^Asking MSBuild' second.log).Count 0
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' second.log).Count 0
    Check 'the program runs' (& .\x64\Release\app.exe) 8
    Check 'the event ran once more' ((Get-Content events.txt) -join ',') 'small Release,small Release'
}

# The project writes the name of the library in its own way, which ninja takes for another file.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== capitals, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-capitals-$mode"
    (Get-Content app.vcxproj -Raw).Replace('</Project></ProjectReference>', '</Project><LinkLibraryDependencies>false</LinkLibraryDependencies></ProjectReference>').Replace('<Link>', '<Link><AdditionalDependencies>BigLibraryName1234.LIB;%(AdditionalDependencies)</AdditionalDependencies><AdditionalLibraryDirectories>$(SolutionDir)X64\$(Configuration)</AdditionalLibraryDirectories>') | Set-Content app.vcxproj -NoNewline
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' first.log).Count 0
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    Add-Content a.cc '// edited'
    Check 'the library is built again and the program with it' (Written 'second' { & $Tool @flags }) 'rc=0 a.obj app.exe biglibraryname1234.lib'
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv2') 'rc=0'
}

# Every library in a directory, as vcpkg has it, and a library in the "library directories" of the project.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== libraries by pattern, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-pattern-$mode"
    $null = Written 'before' { & $msbuild small.sln /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }
    $null = mkdir ext; Move-Item x64\Release\biglibraryname1234.lib ext\one.lib; Remove-Item x64, app -Recurse -ErrorAction Ignore
    $app = Get-Content app.vcxproj -Raw
    $apart = $app.Replace('</Project></ProjectReference>', '</Project><LinkLibraryDependencies>false</LinkLibraryDependencies></ProjectReference>')
    $apart.Replace('<Link>', '<Link><AdditionalDependencies>$(ProjectDir)ext\*.lib;%(AdditionalDependencies)</AdditionalDependencies>') | Set-Content app.vcxproj -NoNewline
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' first.log).Count 0
    Check 'the program runs' (& .\x64\Release\app.exe) 7
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    (Get-Item ext\one.lib).LastWriteTimeUtc = [DateTime]::UtcNow
    Check 'the library is newer' (VisualStudio 'newer') 'rc=0 app.exe'

    # The same with libraries this build makes, and one named in an option.
    foreach ($how in '<AdditionalDependencies>x64\$(Configuration)\*.lib;%(AdditionalDependencies)</AdditionalDependencies>', '<AdditionalOptions>/WHOLEARCHIVE:x64\$(Configuration)\biglibraryname1234.lib</AdditionalOptions>') {
        $apart.Replace('<Link>', "<Link>$how") | Set-Content app.vcxproj -NoNewline
        Remove-Item x64 -Recurse
        Check 'libraries of this build' ((Written 'own' { & $Tool @flags }) -replace ' .*') 'rc=0'
        Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' own.log).Count 0
        Check 'the program runs' (& .\x64\Release\app.exe) 7
        Check 'nothing left for Visual Studio' (VisualStudio 'own2') 'rc=0'
        Check 'and nothing the next time' (Written 'own3' { & $Tool @flags }) 'rc=0'
    }

    $apart.Replace('<Link>', '<Link><AdditionalDependencies>biglibraryname1234.lib;%(AdditionalDependencies)</AdditionalDependencies>').Replace('<OutDir>', '<LibraryPath>x64\$(Configuration);$(LibraryPath)</LibraryPath><OutDir>') | Set-Content app.vcxproj -NoNewline
    Remove-Item x64 -Recurse
    Check 'library directories of the project' ((Written 'dirs' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' dirs.log).Count 0
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv2') 'rc=0'
    Add-Content b.cc '// edited'
    Check 'the library is built again and the program with it' (VisualStudio 'edited') 'rc=0 app.exe b.obj biglibraryname1234.lib'
}

# An event between compiling and linking. CMake has one for libraries that export everything: it reads the objects and writes the .def file.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== pre-link event, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-prelink-$mode"
    (Get-Content app.vcxproj -Raw).Replace('<Link>', '<PreLinkEvent><Command>if not exist "$(IntDir)main.obj" exit /b 3
echo linked %MSFB_TEST% a;b^&amp;c ''d'' 100%%&gt;&gt;"$(ProjectDir)links.txt"</Command></PreLinkEvent><Link>') | Set-Content app.vcxproj -NoNewline
    $env:MSFB_TEST = 'yes'
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' first.log).Count 0
    Check 'the event ran before linking, and only once' ((Get-Content links.txt) -join ',') "linked yes a;b&c 'd' 100%"
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    Remove-Item Env:MSFB_TEST
    (Get-Content app.vcxproj -Raw).Replace('<OutDir>', '<PreLinkEventUseInBuild>false</PreLinkEventUseInBuild><OutDir>') | Set-Content app.vcxproj -NoNewline
    # One of Visual Studio's own objects, which the linker looks for as it does for libraries.
    (Get-Content app.vcxproj -Raw).Replace('<GenerateDebugInformation>', '<AdditionalDependencies>legacy_stdio_float_rounding.obj;%(AdditionalDependencies)</AdditionalDependencies><GenerateDebugInformation>') | Set-Content app.vcxproj -NoNewline
    Add-Content main.cc '// edited'
    Check 'with the event turned off' ((Written 'off' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'it does not run' @(Get-Content links.txt).Count 1
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' off.log).Count 0
    Check 'no environment is left lying around' (Test-Path "$mode.env") $false

    Fresh 'small' "cmake-prelink-$mode"
    Get-ChildItem | Remove-Item -Recurse
    Set-Content CMakeLists.txt "cmake_minimum_required(VERSION 3.20)`nproject(exports CXX)`nadd_library(lib SHARED lib.cc)`nset_target_properties(lib PROPERTIES WINDOWS_EXPORT_ALL_SYMBOLS ON)`nadd_executable(use use.cc)`ntarget_link_libraries(use lib)"
    Set-Content lib.cc 'int answer() { return 42; }'
    Set-Content use.cc "#include <cstdio>`nint answer();`nint main() { printf(`"%d\n`", answer()); }"
    cmake -A x64 . > cmake.log
    $file = (Get-ChildItem exports.sln*).Name
    $flags = '-s', $file, '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build of a CMake solution' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building .:|^Left to' first.log).Count 0
    Check 'the program runs' (& .\Release\use.exe) 42
    Check 'nothing left for Visual Studio' (Written 'devenv' { & $devenv $file /build 'Release|x64' }) 'rc=0'
    Add-Content lib.cc 'int other() { return 1; }'
    Set-Content use.cc "#include <cstdio>`nint answer(); int other();`nint main() { printf(`"%d\n`", answer() + other()); }"
    Check 'one more function' (Written 'second' { & $Tool @flags }) 'rc=0 lib.dll lib.lib lib.obj use.exe use.obj'
    Check 'all of it before MSBuild' @(Select-String '^\s+building .:|^Left to' second.log).Count 0
    Check 'the program runs' (& .\Release\use.exe) 43
    Check 'nothing left for Visual Studio' (Written 'devenv2' { & $devenv $file /build 'Release|x64' }) 'rc=0'
}

# An event or a custom step that runs a program of the same solution.
foreach ($mode in 'small.bff', 'small.ninja', 'step.bff', 'step.ninja') {
    "== pre-build event or step with a program, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-generator-$mode"
    $app = Get-Content app.vcxproj -Raw
    $app -replace '<ItemGroup><(ClCompile|ProjectReference) .*\r?\n', '' -replace '000000000002', '000000000003' -replace '(?=  <Import Project="\$\(VCTargetsPath\)\\Microsoft.Cpp.targets")', "  <ItemGroup><ClCompile Include=`"gen.cc`" /></ItemGroup>`n" | Set-Content gen.vcxproj -NoNewline
    $app.Replace('<Link>', '<PreBuildEvent><Command>"$(OutDir)gen.exe" &gt; "$(ProjectDir)version.h"</Command></PreBuildEvent><Link>').Replace('<ProjectReference Include="big', '<ProjectReference Include="gen.vcxproj"><Project>{8D0F6A10-1111-4A5B-9C11-000000000003}</Project><LinkLibraryDependencies>false</LinkLibraryDependencies></ProjectReference><ProjectReference Include="big') | Set-Content app.vcxproj -NoNewline
    if ($mode -like 'step*') {
        $step = [regex]::Match((Get-Content app.vcxproj -Raw), '(?s)<PreBuildEvent><Command>(.*?)</Command></PreBuildEvent>')
        (Get-Content app.vcxproj -Raw).Replace($step.Value, '') -replace '(?=  <Import Project="\$\(VCTargetsPath\)\\Microsoft.Cpp.targets")', "  <ItemGroup><CustomBuild Include=`"gen.txt`"><Command>$($step.Groups[1].Value)</Command><Outputs>version.h</Outputs><AdditionalInputs>x64\Release\gen.exe</AdditionalInputs></CustomBuild></ItemGroup>`n" | Set-Content app.vcxproj -NoNewline
        Set-Content gen.txt 'x'
    }
    $text = Get-Content small.sln -Raw
    $text = $text.Replace('Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "app"', "Project(`"{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}`") = `"gen`", `"gen.vcxproj`", `"{8D0F6A10-1111-4A5B-9C11-000000000003}`"`nEndProject`nProject(`"{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}`") = `"app`"")
    foreach ($what in 'ActiveCfg', 'Build.0') { $line = "`t`t{8D0F6A10-1111-4A5B-9C11-000000000002}.Release|x64.$what = Release|x64`n"; $text = $text.Replace("`r", '').Replace($line, $line + $line.Replace('000000000002', '000000000003')) }
    Set-Content small.sln $text -NoNewline
    Set-Content gen.cc "#include <cstdio>`nint main() { puts(`"#define O 4`"); }"; Set-Content other.cc "#include `"version.h`"`nint o() { return O; }"
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'the program runs' (& .\x64\Release\app.exe) 7
    $null = Written 'settle' { & $Tool @flags }
    (Get-Content gen.cc -Raw).Replace('O 4', 'O 5') | Set-Content gen.cc -NoNewline
    Check 'another generator' ((Written 'second' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'what it writes is in the program' (& .\x64\Release\app.exe) 8
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    $null = Written 'third' { & $Tool @flags }
    Check 'the generator is no reason to ask again' @(Select-String '^Asking MSBuild' third.log).Count 0
    Check 'still in the program' (& .\x64\Release\app.exe) 8
}

# Steps after the link, which want the program: one of the project's own, and the manifest beside it.
foreach ($mode in 'small.bff', 'small.ninja', 'link.bff') {
    "== steps after the link, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-after-$mode"
    (Get-Content app.vcxproj -Raw).Replace('<OutDir>', '<EmbedManifest>false</EmbedManifest><OutDir>').Replace('<Link>', '<CustomBuildStep><Command>"$(TargetPath)" &gt; ran.txt</Command><Outputs>ran.txt</Outputs><Inputs>$(TargetPath)</Inputs></CustomBuildStep><Link>') | Set-Content app.vcxproj -NoNewline
    if ($mode -eq 'link.bff') { (Get-Content app.vcxproj -Raw).Replace('<OutDir>', '<CustomBuildAfterTargets>Link</CustomBuildAfterTargets><OutDir>') | Set-Content app.vcxproj -NoNewline }
    # And one that wants a static library.
    (Get-Content biglibraryname1234.vcxproj -Raw).Replace('</ItemDefinitionGroup>', '<CustomBuildStep><Command>copy "$(TargetPath)" copied.bin</Command><Outputs>copied.bin</Outputs><Inputs>$(TargetPath)</Inputs></CustomBuildStep></ItemDefinitionGroup>') | Set-Content biglibraryname1234.vcxproj -NoNewline
    $null = Written 'reference' { & $msbuild small.sln /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }
    Check 'the step runs with MSBuild alone' (Get-Content ran.txt) 7
    Check 'and there is a manifest' (Test-Path x64\Release\app.exe.manifest) $true
    Check 'the step of the library too' (Test-Path copied.bin) $true
    Remove-Item x64 -Recurse; Remove-Item ran.txt, copied.bin
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'without a word about errors' (Select-String 'error|warning' first.log | ForEach-Object Line) ''
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
    Check 'the step ran' (Get-Content ran.txt) 7
    Check 'the step of the library too' (Test-Path copied.bin) $true
    Check 'and there is a manifest' (Test-Path x64\Release\app.exe.manifest) $true
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    Check 'msfastbuild with nothing to do' (Written 'nothing' { & $Tool @flags }) 'rc=0'
    Check 'and without asking for the command lines again' @(Select-String '^Asking MSBuild' nothing.log).Count 0
}

# Projects MSBuild can't build: an installer, a Fortran project. Visual Studio builds them afterwards, if it can.
"== a project MSBuild doesn't know"
$solution = 'small'; $config = 'Release'
Fresh $solution 'small-unknown'
$text = (Get-Content small.sln -Raw).Replace("`r", '')
$text = $text.Replace('Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "app"', "Project(`"{54435603-DBB4-11D2-8724-00A0C9A8B90C}`") = `"setup`", `"setup.vdproj`", `"{8D0F6A10-1111-4A5B-9C11-000000000009}`"`nEndProject`nProject(`"{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}`") = `"app`"")
foreach ($what in 'ActiveCfg', 'Build.0') { $line = "`t`t{8D0F6A10-1111-4A5B-9C11-000000000002}.Release|x64.$what = Release|x64`n"; $text = $text.Replace($line, $line + $line.Replace('000000000002', '000000000009').Replace('= Release|x64', '= Release')) }
Set-Content small.sln $text -NoNewline
Set-Content setup.vdproj "`"DeployProject`"`n{`n`"VSVersion`" = `"3:800`"`n}"
$alone = Written 'alone' { & $msbuild small.sln /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }
"      MSBuild alone: $alone"; Select-String 'setup' alone.log | Select-Object -First 2 | ForEach-Object { "      $($_.Line.Trim())" }
Remove-Item x64 -Recurse
$flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', 'small.bff'
Check 'first build' (Written 'first' { & $Tool @flags }) $alone
Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
$null = Written 'again' { & $Tool @flags }
Check 'and without asking for the command lines again' @(Select-String '^Asking MSBuild' again.log).Count 0

# What the compiler writes beside the object: assembler, browser files, comments, lists of includes. Visual Studio's Clean deletes it.
# And sources put together in one, which are made while MSBuild builds.
foreach ($mode in 'small.bff', 'small.ninja', 'cache.bff', 'unity.bff', 'unity.ninja') {
    "== more files from the compiler, $mode"
    $solution = 'small'; $config = 'Release'
    function Prepare($dir) {
        Fresh $solution $dir
        (Get-Content app.vcxproj -Raw).Replace('<ClCompile><Multi', '<ClCompile><AssemblerOutput>All</AssemblerOutput><BrowseInformation>true</BrowseInformation><GenerateXMLDocumentationFiles>true</GenerateXMLDocumentationFiles><GenerateSourceDependencies>true</GenerateSourceDependencies><Multi') | Set-Content app.vcxproj -NoNewline
        if ($mode -like 'unity*') { (Get-Content app.vcxproj -Raw).Replace('<ClCompile><Ass', '<ClCompile><CompileAs>CompileAsCpp</CompileAs><Ass').Replace('<ConfigurationType>', '<EnableUnitySupport>true</EnableUnitySupport><ConfigurationType>') | Set-Content app.vcxproj -NoNewline }
    }
    function Files { (Get-ChildItem . -Recurse -File -Force | Where-Object { $_.FullName -notmatch '\\\.vs\\|\.calls\\|\.ninja\.d\\|FileListAbsolute' -and $_.Extension -notin '.log', '.tlog', '.recipe', '.ipdb', '.iobj', '.lastbuildstate', '.fdb', '.exp' -and $_.Name -notlike "$mode*" } | ForEach-Object { $_.FullName.Substring("$pwd\".Length) } | Sort-Object) -join ' ' }
    Prepare "small-more-reference-$mode"
    # The name of a unity file is made from the directory it is in.
    function Plain($names) { "$names" -replace 'unity_[0-9a-z]{16}', 'unity_NAME' }
    $want = Plain (Written 'reference' { & $msbuild small.sln /nologo /nr:false /p:Configuration=Release /p:Platform=x64 }); $made = Plain (Files)
    "      $made"
    & $devenv small.sln /clean 'Release|x64' | Out-Null; $cleaned = Plain (Files)
    Prepare "small-more-$mode"
    $flags = @('-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode)
    if ($mode -eq 'cache.bff') { $env:FASTBUILD_CACHE_PATH = "$Work\cache-more"; $flags += '-z', '-a-cache' }
    Check 'first build' (Plain (Written 'first' { & $Tool @flags })) $want
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
    if ($mode -like 'unity*') { Check 'one object for two sources' ($made -like '*unity_*.obj*') $true }
    Check 'the same files' (Plain (Files)) $made
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    & $devenv small.sln /clean 'Release|x64' | Out-Null
    Check 'and Clean leaves the same' (Plain (Files)) $cleaned
    Check 'then everything is built again' (Plain (Written 'again' { & $Tool @flags })) $want
    Check 'the same files again' (Plain (Files)) $made
    Get-ChildItem *.vcxproj | ForEach-Object { $_.LastWriteTimeUtc = [DateTime]::UtcNow }
    $null = Written 'touched' { & $Tool @flags }
    Check 'and the same commands' (Select-String '^MSBuild asked' touched.log).Line (Select-String '^MSBuild asked' first.log).Line
}
Remove-Item Env:FASTBUILD_CACHE_PATH -ErrorAction SilentlyContinue

# Code analysis with a rule set of the project's own, which includes another one.
foreach ($mode in 'small.bff', 'small.ninja', 'pch.bff', 'nocore.bff') {
    "== code analysis, $mode"
    $solution = 'small'; $config = 'Release'
    function Prepare($dir) {
        Fresh $solution $dir
        (Get-Content app.vcxproj -Raw).Replace('<OutDir>', '<RunCodeAnalysis>true</RunCodeAnalysis><CodeAnalysisRuleSet>own.ruleset</CodeAnalysisRuleSet><OutDir>').Replace('<ClCompile Include="other.cc" />', '<ClCompile Include="other.cc" /><ClCompile Include="warn.cc" />') | Set-Content app.vcxproj -NoNewline
        Set-Content warn.cc 'int warn(int* p) { if (!p) return *p; int x = 3; return x; }'
        if ($mode -like 'nocore*') { (Get-Content app.vcxproj -Raw).Replace('<ConfigurationType>', '<EnableCppCoreCheck>false</EnableCppCoreCheck><ConfigurationType>') | Set-Content app.vcxproj -NoNewline }
        if ($mode -like 'pch*') {
            Set-Content pch.h '#include <cstdio>'; Set-Content pch.cc '#include "pch.h"'
            Set-Content warn.cc ("#include `"pch.h`"`n" + (Get-Content warn.cc -Raw)) -NoNewline
            (Get-Content app.vcxproj -Raw).Replace('<ClCompile Include="warn.cc" />', '<ClCompile Include="pch.cc"><PrecompiledHeader>Create</PrecompiledHeader><PrecompiledHeaderFile>pch.h</PrecompiledHeaderFile></ClCompile><ClCompile Include="warn.cc"><PrecompiledHeader>Use</PrecompiledHeader><PrecompiledHeaderFile>pch.h</PrecompiledHeaderFile></ClCompile>') | Set-Content app.vcxproj -NoNewline
        }
        Set-Content own.ruleset '<?xml version="1.0"?><RuleSet Name="o" ToolsVersion="10.0"><Include Path="more.ruleset" Action="Default" /></RuleSet>'
        Set-Content more.ruleset '<?xml version="1.0"?><RuleSet Name="m" ToolsVersion="10.0"><Rules AnalyzerId="Microsoft.Analyzers.NativeCodeAnalysis" RuleNamespace="Microsoft.Rules.Native"><Rule Id="C6011" Action="Warning" /><Rule Id="C26496" Action="Warning" /><Rule Id="C26440" Action="Warning" /></Rules></RuleSet>'
    }
    function Found($log) { @(Select-String 'warning C\d+' "$log.log" | ForEach-Object { ($_.Line -replace '^\s*(\d+>)?', '').Trim() } | Select-Object -Unique | Sort-Object) -join "`n" }
    Prepare "small-analysis-reference-$mode"
    $want = Written 'reference' { & $msbuild small.sln /nologo /nr:false /v:m /p:Configuration=Release /p:Platform=x64 }; $made = Files; $found = (Found 'reference') -replace 'small-analysis-reference', 'small-analysis'
    "      $found"
    Check 'the analysis runs, with or without the C++ Core Check' (($found -match 'C6011') -and (($found -match 'C264') -ne ($mode -like 'nocore*'))) $true
    $again = VisualStudio 'devenv'
    & $devenv small.sln /clean 'Release|x64' | Out-Null; $cleaned = Files
    Prepare "small-analysis-$mode"
    $flags = @('-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode)
    Check 'first build' (Written 'first' { & $Tool @flags }) $want
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)|^Left to' first.log | ForEach-Object Line) $null
    Check 'the same files' (Files) $made
    Check 'the same warning' (Found 'first') $found
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') $again
    (Get-Content more.ruleset -Raw).Replace('Action="Warning"', 'Action="None"') | Set-Content more.ruleset -NoNewline
    Check 'another rule set' (Written 'rules' { & $Tool @flags }) $(if ($mode -like 'pch*') { 'rc=0 app.exe app.pch main.obj other.obj pch.obj warn.obj' } else { 'rc=0 app.exe main.obj other.obj warn.obj' })
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' rules.log | ForEach-Object Line) $null
    Check 'no warning' (Found 'rules') ''
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv2') 'rc=0'
    & $devenv small.sln /clean 'Release|x64' | Out-Null
    Check 'and Clean leaves the same' (Files) $cleaned
}

# A DLL takes from a static library only what it needs. The rest may need something that isn't there.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== a DLL with a static library, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-dll-$mode"
    (Get-Content app.vcxproj -Raw).Replace('>Application<', '>DynamicLibrary<') | Set-Content app.vcxproj -NoNewline
    (Get-Content biglibraryname1234.vcxproj -Raw).Replace('<ClCompile Include="b.cc" />', '<ClCompile Include="b.cc" /><ClCompile Include="unused.cc" />') | Set-Content biglibraryname1234.vcxproj -NoNewline
    Set-Content unused.cc "int nowhere();`nint unused() { return nowhere(); }"
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' (Written 'first' { & $Tool @flags }) 'rc=0 a.obj app.dll app.res b.obj biglibraryname1234.lib main.obj other.obj unused.obj'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
}

# A target that runs when the project or something it imports is newer than what it makes, as C++/WinRT, Qt and others have them.
foreach ($mode in 'small.bff', 'small.ninja') {
    "== a target of the project, $mode"
    $solution = 'small'; $config = 'Release'
    Fresh $solution "small-target-$mode"
    (Get-Content app.vcxproj -Raw) -replace '</Project>\s*$', '<Target Name="MakeHeader" BeforeTargets="ClCompile" Inputs="$(MSBuildAllProjects);version.txt" Outputs="version.h"><Copy SourceFiles="version.txt" DestinationFiles="version.h" /><Touch Files="version.h" /><Exec Command="echo made&gt;&gt;made.txt" /></Target></Project>' | Set-Content app.vcxproj -NoNewline
    Set-Content version.txt '#define O 4'; Set-Content other.cc "#include `"version.h`"`nint o() { return O; }"
    $flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'all of it before MSBuild' @(Select-String '^\s+building (?!.*app\.res)' first.log).Count 0
    Check 'the target ran once' @(Get-Content made.txt).Count 1
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    $null = Written 'regen' { & $Tool @flags -r }
    Check 'nor does it run when asked for the command lines again' @(Get-Content made.txt).Count 1
    Set-Content version.txt '#define O 5'
    $null = Written 'second' { & $Tool @flags }
    Check 'its input has changed' (& .\x64\Release\app.exe) 8
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv2') 'rc=0'
}

# A type library, which no list of included files names.
foreach ($mode in 'mixed.bff', 'mixed.ninja') {
    "== type library, $mode"
    $solution = 'mixed'; $config = 'Release'
    Fresh $solution "mixed-import-$mode"
    Add-Content thing.idl "[uuid(8D0F6A10-3333-4A5B-9C11-0000000000BB), version(1.0)] library ThingLib { typedef enum Value { TheValue = 5 } Value; };"
    Set-Content idl.cc "#import `"thing.tlb`" no_namespace`n#include <cstdio>`nint main() { printf(`"%d\n`", (int)TheValue); }"
    $flags = '-s', 'mixed.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-o', $mode
    Check 'first build' ((Written 'first' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'the program runs' (& .\x64\Release\idl.exe) 5
    (Get-Content thing.idl -Raw).Replace('= 5', '= 6') | Set-Content thing.idl -NoNewline
    Check 'another type library' ((Written 'second' { & $Tool @flags }) -replace ' .*') 'rc=0'
    Check 'the program has it' (& .\x64\Release\idl.exe) 6
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    $null = Written 'settle' { & $Tool @flags }
    Check 'msfastbuild with nothing to do' (Written 'nothing' { & $Tool @flags }) 'rc=0'
}

"== cache"
$solution = 'small'; $config = 'Release'
Fresh $solution 'small-cache'
$env:FASTBUILD_CACHE_PATH = "$Work\cache"
$flags = '-s', 'small.sln', '-c', 'Release', '-f', 'x64', '-b', $FBuild, '-z', '-a-cache -summary'
$first = Written 'first' { & $Tool @flags }
& $devenv small.sln /clean "Release|x64" | Out-Null
Check 'everything is gone' @(Get-ChildItem x64 -Recurse -Include *.obj, *.exe).Count 0
Check 'and made again' (Written 'again' { & $Tool @flags }) $first
Check 'the objects from the cache' (Select-String 'Hits\s*:\s*(\d+)' again.log | Select-Object -First 1 | ForEach-Object { $_.Matches[0].Groups[1].Value }) 4
Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'

# FASTBuild reads the headers itself. It doesn't know INCLUDE and doesn't look into /D.
"== light cache"
Fresh $solution 'small-light'
$null = New-Item -ItemType Directory env
$headers = @{ 'common.h' = 'C'; 'env\env.h' = 'E'; 'later.h' = 'L' }; $values = @{ C = 100; E = 20; L = 3 }
function Write-Header($name, $value) { Set-Content $name "#pragma once`nint a(); int b();`n#define $($headers[$name]) $value" }
$headers.Keys | ForEach-Object { Write-Header $_ $values[$headers[$_]] }
Set-Content main.cc "#include <cstdio>`n#include `"common.h`"`n#include <env.h>`nint o(); int main() { printf(`"%d\n`", C + E + o()); }"
Set-Content other.cc "#include LATER`nint o() { return L; }"
(Get-Content app.vcxproj -Raw).Replace('<IntDir>', '<IncludePath>$(IncludePath);$(ProjectDir)env</IncludePath><IntDir>').Replace('<ClCompile Include="other.cc" />',
    '<ClCompile Include="other.cc"><PreprocessorDefinitions>LATER="later.h";%(PreprocessorDefinitions)</PreprocessorDefinitions></ClCompile>') | Set-Content app.vcxproj -NoNewline
$env:FASTBUILD_CACHE_PATH = "$Work\cache-light"
$flags += '--light-cache'
function Again($name) {
    & $devenv small.sln /clean "Release|x64" | Out-Null
    $script:rc = (Written $name { & $Tool @flags }) -replace ' .*'
    $script:hits = Select-String 'Hits\s*:\s*(\d+)' "$name.log" | Select-Object -First 1 | ForEach-Object { $_.Matches[0].Groups[1].Value }
}
Again 'fill'
Check 'it builds' $rc 'rc=0'
Check 'the program runs' (& .\x64\Release\app.exe) 123
$bff = Get-Content .vs\msfastbuild\small-Release-x64\build.bff -Raw
$both = [regex]::Matches($bff, "Compiler\('cc_").Count; $light = [regex]::Matches($bff, 'UseLightCache_Experimental = true').Count
# The library, the program, and other.cc with the normal cache.
Check 'three compilers, two with the light cache' "$both $light" '3 2'
Again 'light'
Check 'the objects from the cache' "$rc $hits" 'rc=0 4'
foreach ($name in $headers.Keys) {
    Write-Header $name 500
    Again 'changed'
    Check "$name changed" "$rc $(& .\x64\Release\app.exe)" "rc=0 $(623 - $values[$headers[$name]])"
    Check 'nothing left for Visual Studio' (VisualStudio 'devenv') 'rc=0'
    Write-Header $name $values[$headers[$name]]
}
Again 'back'
Check 'everything as it was, from the cache' "$rc $hits $(& .\x64\Release\app.exe)" 'rc=0 4 123'
Remove-Item Env:FASTBUILD_CACHE_PATH

# A build that is stopped in the middle, the way the extension does it.
$slow = 24
foreach ($mode in 'slow.bff', 'slow.ninja') {
    "== stopped, $mode"
    $solution = 'slow'; $config = 'Release'
    Fresh $solution "slow-$mode"
    1..$slow | ForEach-Object { "#include <regex>`n#include <windows.h>`nint f$_(const char* s) { return std::regex_match(s, std::regex(`"a+$_`")); }" | Set-Content "f$_.cc" }
    $flags = "-s slow.sln -c Release -f x64 -b `"$FBuild`" -o $mode --host msfastbuild-test"
    $stop = [Threading.EventWaitHandle]::new($false, 'ManualReset', 'msfastbuild-test')
    $run = Start-Process $Tool $flags -PassThru -NoNewWindow:$false -WindowStyle Hidden
    $null = $run.Handle
    while (-not $run.HasExited -and @(Get-ChildItem x64\Release\*.obj -ErrorAction Ignore).Count -lt 3) { Start-Sleep -Milliseconds 50 }
    $null = $stop.Set(); $since = [Diagnostics.Stopwatch]::StartNew()
    Check 'it ends within 20 s' $run.WaitForExit(20000) $true
    "      after $([int]$since.ElapsedMilliseconds) ms, with $(@(Get-ChildItem x64\Release\*.obj).Count) of $slow objects made"
    Check 'and says it was stopped' $run.ExitCode 3
    Check 'before it was done' (Test-Path x64\Release\slow.exe) $false
    Start-Sleep 1
    Check 'no tool is left running' ((Get-Process FBuild, ninja, cl, link, MSBuild -ErrorAction Ignore | Where-Object StartTime -ge $run.StartTime | ForEach-Object Name) -join ' ') ''
    $stop.Dispose()
    Check 'Visual Studio builds the rest' ((VisualStudio 'devenv') -replace ' .*') 'rc=0'
    Check 'the program runs' (& .\x64\Release\slow.exe) $slow
}
End-Tests
