# msfastbuild

msfastbuild builds Visual Studio solutions with [FASTBuild](https://fastbuild.org), without changing the solution or writing a FASTBuild script by hand. It asks MSBuild how it would call the compiler and the linker, writes the `.bff` file FASTBuild needs, runs it, and then leaves Visual Studio in a state where F5 rebuilds only what you edit. That gets you FASTBuild's caching and distribution and still a normal Visual Studio project to work in.

It started as [liamkf/msfastbuild](https://github.com/liamkf/msfastbuild) by Liam Flookes and Yassine Riahi, who wrote it for Visual Studio 2015 and stopped working on it in 2022. This is its continuation for current versions of Visual Studio, under the same MIT license. It is developed against Visual Studio 2026; the largest solution it is used on, [PCSX-Redux](https://github.com/pcsx-redux/pcsx-redux), has 53 projects and about 1240 object files.

## Getting started

You need:

- Windows with Visual Studio 2017 or later and its C++ tools. Only Visual Studio 2026 is tested.
- `FBuild.exe` from [FASTBuild](https://fastbuild.org/docs/download.html), on the PATH or given with `-b`. Version 1.15 is tested.
- The .NET SDK, to build msfastbuild: `dotnet build -c Release msfastbuild`. The result is in `msfastbuild\bin\Release\net48`; keep the files there together.

Then, for the Release x64 configuration of a solution:

    msfastbuild -s MySolution.sln -c Release -f x64 -x -o MySolution-release.bff

`-o` names the file with the commands for the whole solution. What happens then:

1. MSBuild runs over the solution once with a small program, `fbtrack.exe`, in place of the compiler, linker, librarian and resource compiler. It only writes down how it was called. Custom build steps really run here, so generated headers exist. This is only repeated after a project, a property sheet or the input of a custom step has changed.
2. FASTBuild builds what was written down.
3. MSBuild runs once more. It builds what is missing, if anything, runs the build events, and writes the files by which Visual Studio knows what is up to date.

So the options are the ones Visual Studio uses, and a file FASTBuild can't build is still built. msfastbuild lists those under "Left to MSBuild".

### ninja

With a name that ends in `.ninja`, `-o MySolution-release.ninja` writes the same commands for [ninja](https://ninja-build.org) and builds with the one that comes with Visual Studio. FASTBuild isn't needed then, but there is no cache and no distribution either.

### Without `-x`

Older versions of msfastbuild worked the options out from the project files. That still exists: `-o NAME.bff -t` without `-x`. It leaves projects to MSBuild that have custom build steps or assembler files. Some rare settings are ignored. Without `-t`, those projects are an error and the next F5 rebuilds everything. Without `-o`, FASTBuild runs once for each project, one after another.

## In Visual Studio

There is an [extension](extension/README.md) that adds the build to Visual Studio's Build menu, brings FASTBuild along and shows the jobs while they run. It isn't on the marketplace yet. Each run of the [tests](https://github.com/rixnobis/msfastbuild/actions/workflows/build.yml) on GitHub has a current `msfastbuild.vsix` among its artifacts, and `dotnet build -c Release msfastbuild` followed by `MSBuild extension\extension.csproj /restore /p:Configuration=Release /p:FBuildDir=DIRECTORY_OF_FBUILD` makes one.

Without it, add one entry under Tools > External Tools for each configuration you build:

- Command: the path to `msfastbuild.exe`
- Arguments: `-s "$(SolutionDir)$(SolutionFileName)" -o "$(SolutionDir)fbuild-debug.bff" -x -c Debug -f x64 -a"-dist -ide"`
- Initial directory: `$(SolutionDir)`
- Use Output window: checked

`-ide` makes FASTBuild print errors so that you can click them in the Output window.

### F5 after a FASTBuild

Visual Studio decides what is up to date from tracking files that MSBuild writes while it runs the tools. FASTBuild doesn't write them, so after FASTBuild alone the next F5 would rebuild everything.

That is what the last step is for (`-x` includes it, otherwise it is `-t`). `fbtrack.exe` stands in for the tools again. For each output that FASTBuild made and that is newer than its inputs, `fbtrack` reports what was read and written and leaves the file alone. For anything else it runs the real tool. MSBuild writes its own tracking files on the way, and F5 then rebuilds only what an edit touches. On PCSX-Redux this step takes about 14 seconds.

Resource files go to the real compiler in this step, as FASTBuild doesn't list what they include. It has not been tried with `-u`.

If you use neither `-x` nor `-t`, you can still start the debugger on what FASTBuild built: set Tools > Options > Projects and Solutions > Build and Run > "On Run, when projects are out of date" to "Never build".

## Options

| Option | Meaning |
|---|---|
| `-s FILE` | The solution. |
| `-p FILE` | One project, alone or with `-s`, instead of the whole solution. With `-s` and `-x` it is built with what it needs. |
| `-c NAME`, `-f NAME` | Configuration and platform. Default: `Debug` and `Win32`. |
| `-o FILE` | Write all projects into this one `.bff` file. |
| `-x` | With `-o`: build with the command lines MSBuild uses, see above. |
| `-t` | With `-o`, included in `-x`: let MSBuild write its tracking files afterwards. |
| `-z` | Compile with `/Z7` where the project asks for `/Zi` or `/ZI`. FASTBuild can only cache objects that hold their own debug information. Files with a precompiled header stay as they are, or Visual Studio could not use the header afterwards. |
| `-a"ARGS"` | Arguments for FASTBuild. Default: `-dist`. For the cache, use `-a"-cache"` together with `-z`. |
| `-b FILE` | Path of `FBuild.exe`. |
| `-g` | Write the `.bff` file and stop. |
| `-u` | Combine source files into unity files. Not every project compiles that way. |
| `-v NAME` | Visual Studio to use: its major version, for instance `18`, or its directory. Default: the newest one installed. |
| `--host NAME` | For programs that run msfastbuild: the output is UTF-8, and the build stops when the Windows event of this name is set. The exit code is then 3. |

A value can follow its option directly. For one that starts with a dash, do it that way: `-a"-dist -ide"`.

## What works

- Projects with different configurations in one solution configuration, as set in the Configuration Manager.
- ClangCl and MSVC projects in the same solution.
- Resource files and manifests.
- DLLs that NuGet packages place next to the program.
- Distributed builds. The Windows worker of FASTBuild also runs under Wine on Linux.
- With `-x`: custom build steps, build events, precompiled headers, assembler files, DLLs with import libraries, and solutions made by CMake.

Each push is tested with Visual Studio 2026: source files, headers and custom step inputs of the solutions in [tests](tests) are edited one by one, and Visual Studio must rebuild the same files after msfastbuild as after its own build. Unity files (`-u`) have no tests.

## What doesn't

- C++ modules and `/clr` are left to MSBuild, as are assembler and MIDL files. FASTBuild gains nothing there.
- For FASTBuild, object files need names made from the source file's name, with an optional prefix. Others are left to MSBuild.
- Without `-x`, pre-link events, "Use Library Dependency Inputs", `AssemblerListingLocation`, `DesigntimePreprocessorDefinitions` and `ProfileGuidedDatabase` are ignored.

If a solution doesn't build, please [open an issue](https://github.com/rixnobis/msfastbuild/issues) with the output of msfastbuild and, if you can share it, the project file.

## License

MIT, see [license.txt](license.txt). Copyright of the original: Known Shippable (Yassine Riahi and Liam Flookes).
