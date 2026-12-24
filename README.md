# msfastbuild

msfastbuild builds Visual Studio solutions with [FASTBuild](https://fastbuild.org), without changing the solution or writing a FASTBuild script by hand. It reads the `.sln` and `.vcxproj` files, writes the `.bff` file FASTBuild needs, runs it, and then leaves Visual Studio in a state where F5 rebuilds only what you edit. That gets you FASTBuild's caching and distribution and still a normal Visual Studio project to work in.

It started as [liamkf/msfastbuild](https://github.com/liamkf/msfastbuild) by Liam Flookes and Yassine Riahi, who wrote it for Visual Studio 2015 and stopped working on it in 2022. This is its continuation for current versions of Visual Studio, under the same MIT license. It is developed against Visual Studio 2026; the largest solution it is used on, [PCSX-Redux](https://github.com/pcsx-redux/pcsx-redux), has 53 projects and about 1240 object files.

## Getting started

You need:

- Windows with Visual Studio 2017 or later and its C++ tools. Only Visual Studio 2026 is tested.
- `FBuild.exe` from [FASTBuild](https://fastbuild.org/docs/download.html), on the PATH or given with `-b`. Version 1.15 is tested.
- The .NET SDK, to build msfastbuild: `dotnet build -c Release msfastbuild`. The result is in `msfastbuild\bin\Release\net48`; keep the files there together.

Then, for the Release x64 configuration of a solution:

    msfastbuild -s MySolution.sln -c Release -f x64 -o MySolution-release.bff -t

`-o` puts every project into one `.bff` file, so FASTBuild schedules the whole solution at once. `-t` prepares the next build in Visual Studio, see below. Without `-o`, FASTBuild runs once for each project, one after another.

## In Visual Studio

Add one entry under Tools > External Tools for each configuration you build, as External Tools can't tell which one is active:

- Command: the path to `msfastbuild.exe`
- Arguments: `-s "$(SolutionDir)$(SolutionFileName)" -o "$(SolutionDir)fbuild-debug.bff" -t -c Debug -f x64 -a"-dist -ide"`
- Initial directory: `$(SolutionDir)`
- Use Output window: checked

`-ide` makes FASTBuild print errors so that you can click them in the Output window.

### F5 after a FASTBuild

Visual Studio decides what is up to date from tracking files that MSBuild writes while it runs the tools. FASTBuild doesn't write them, so without `-t` the next F5 rebuilds everything.

With `-t`, msfastbuild runs MSBuild once after FASTBuild, with `fbtrack.exe` in place of the compiler, linker, librarian and resource compiler. For each output that FASTBuild made and that is newer than its inputs, `fbtrack` reports what was read and written and leaves the file alone. For anything else it runs the real tool. MSBuild writes its own tracking files on the way, and F5 then rebuilds only what an edit touches. On PCSX-Redux this step takes about 14 seconds.

Files that use a precompiled header go to the real compiler in this step, as FASTBuild doesn't list what the header includes. `-t` has not been tried with ClangCl or `-u`.

If you don't use `-t`, you can still start the debugger on what FASTBuild built: set Tools > Options > Projects and Solutions > Build and Run > "On Run, when projects are out of date" to "Never build".

## Options

| Option | Meaning |
|---|---|
| `-s FILE` | The solution. |
| `-p FILE` | One project, alone or with `-s`, instead of the whole solution. |
| `-c NAME`, `-f NAME` | Configuration and platform. Default: `Debug` and `Win32`. |
| `-o FILE` | Write all projects into this one `.bff` file. |
| `-t` | With `-o`: let MSBuild write its tracking files afterwards. |
| `-z` | Compile with `/Z7` where the project asks for `/Zi` or `/ZI`. FASTBuild can only cache objects that hold their own debug information. Files with a precompiled header stay as they are, or Visual Studio could not use the header afterwards. |
| `-a"ARGS"` | Arguments for FASTBuild. Default: `-dist`. For the cache, use `-a"-cache"` together with `-z`. |
| `-b FILE` | Path of `FBuild.exe`. |
| `-g` | Write the `.bff` file and stop. |
| `-u` | Combine source files into unity files. Not every project compiles that way. |
| `-v NUMBER` | Major version of Visual Studio, for instance `18`. Default: the newest one installed. |

A value can follow its option directly. For one that starts with a dash, do it that way: `-a"-dist -ide"`.

## What works

- Projects with different configurations in one solution configuration, as set in the Configuration Manager.
- ClangCl and MSVC projects in the same solution.
- Resource files and manifests.
- DLLs that NuGet packages place next to the program.
- Distributed builds. The Windows worker of FASTBuild also runs under Wine on Linux.

Precompiled headers, unity files and build events are supported, but this version has no tests for them yet.

## What doesn't

- Projects with custom build steps, MASM, NASM or ARM assembler files are refused with an error.
- Pre-link events, MIDL files and C++ modules are ignored.
- "Use Library Dependency Inputs", `AssemblerListingLocation`, `DesigntimePreprocessorDefinitions` and `ProfileGuidedDatabase` are ignored.
- Object files need names made from the source file's name, with an optional prefix.

If a solution doesn't build, please [open an issue](https://github.com/rixnobis/msfastbuild/issues) with the output of msfastbuild and, if you can share it, the project file.

## License

MIT, see [license.txt](license.txt). Copyright of the original: Known Shippable (Yassine Riahi and Liam Flookes).
