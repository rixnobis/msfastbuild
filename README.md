# msfastbuild

msfastbuild builds Visual Studio solutions with [FASTBuild](https://fastbuild.org), without changing the solution or writing a FASTBuild script by hand. It asks MSBuild how it would call the compiler and the linker, writes the `.bff` file FASTBuild needs, runs it, and then leaves Visual Studio in a state where F5 rebuilds only what you edit. That gets you FASTBuild's caching and distribution and still a normal Visual Studio project to work in.

It started as [liamkf/msfastbuild](https://github.com/liamkf/msfastbuild) by Liam Flookes and Yassine Riahi, who wrote it for Visual Studio 2015 and stopped working on it in 2022. This is its continuation for current versions of Visual Studio, under the same MIT license. It is developed against Visual Studio 2026; the largest solution it is used on, [PCSX-Redux](https://github.com/pcsx-redux/pcsx-redux), has 53 projects and about 1240 object files.

## Getting started

You need:

- Windows with Visual Studio 2017 or later and its C++ tools. Visual Studio 2026 and 2022 are tested.
- `FBuild.exe` from [FASTBuild](https://fastbuild.org/docs/download.html), on the PATH or given with `-b`. Version 1.15 is tested.
- The .NET SDK, to build msfastbuild: `dotnet build -c Release msfastbuild`. The result is in `msfastbuild\bin\Release\net48`; keep the files there together.

Then, for the Release x64 configuration of a solution:

    msfastbuild -s MySolution.sln -c Release -f x64

What happens then:

1. MSBuild runs over the solution once with a small program, `fbtrack.exe`, in place of the compiler, linker, librarian and resource compiler. It only writes down how it was called. Custom build steps and pre-build events really run here, so generated headers exist. This is only repeated after a project, a property sheet or the input of a custom step has changed; otherwise only the pre-build events run.
2. FASTBuild builds what was written down.
3. MSBuild runs once more. It builds what is missing, if anything, runs the events after the build, and writes the files by which Visual Studio knows what is up to date.

So the options are the ones Visual Studio uses, and a file FASTBuild can't build is still built. msfastbuild lists those under "Left to MSBuild".

### ninja

With a name that ends in `.ninja`, `-o MySolution-release.ninja` writes the same commands for [ninja](https://ninja-build.org) and builds with the one that comes with Visual Studio. FASTBuild isn't needed then, but there is no cache and no distribution either. ninja doesn't notice changes to headers in folders with `Program Files` or `Microsoft Visual Studio` in their name.

## In Visual Studio

There is an [extension](https://marketplace.visualstudio.com/items?itemName=Grumpycoders.msfastbuild) on the marketplace, as a preview, that adds the build to Visual Studio's Build menu, brings FASTBuild along and shows the jobs while they run. [Its own page](extension/README.md) says more. Each run of the [tests](https://github.com/rixnobis/msfastbuild/actions/workflows/build.yml) on GitHub has a current `msfastbuild.vsix` among its artifacts, and `dotnet build -c Release msfastbuild` followed by `MSBuild extension\extension.csproj /restore /p:Configuration=Release /p:FBuildDir=DIRECTORY_OF_FBUILD` makes one.

Without it, add one entry under Tools > External Tools for each configuration you build:

- Command: the path to `msfastbuild.exe`
- Arguments: `-s "$(SolutionDir)$(SolutionFileName)" -c Debug -f x64 -a"-ide"`
- Initial directory: `$(SolutionDir)`
- Use Output window: checked

`-ide` makes FASTBuild print errors so that you can click them in the Output window.

### F5 after a FASTBuild

Visual Studio decides what is up to date from tracking files that MSBuild writes while it runs the tools. FASTBuild doesn't write them, so after FASTBuild alone the next F5 would rebuild everything.

That is what the last step is for. `fbtrack.exe` stands in for the tools again. For each output that FASTBuild made and that is newer than its inputs, `fbtrack` reports what was read and written and leaves the file alone. For anything else it runs the real tool. MSBuild writes its own tracking files on the way, and F5 then rebuilds only what an edit touches. On PCSX-Redux this step takes about 14 seconds.

Resource files go to the real compiler in this step, as FASTBuild doesn't list what they include.

## Options

| Option | Meaning |
|---|---|
| `-s FILE` | The solution. |
| `-p FILE` | One project: with `-s` that project of the solution and what it needs, otherwise the project by itself. |
| `-c NAME`, `-f NAME` | Configuration and platform. Default: `Debug` and `x64`. |
| `-o FILE` | The file to write, for ninja when the name ends in `.ninja`. Default: a `.bff` file in `.vs\msfastbuild` beside the solution. |
| `-z` | Compile with `/Z7` where the project asks for `/Zi` or `/ZI`. FASTBuild can only cache objects that hold their own debug information. Files with a precompiled header stay as they are, or Visual Studio could not use the header afterwards. |
| `-a"ARGS"` | Arguments for FASTBuild: `-a"-dist"` to use other machines, `-a"-cache"` together with `-z` for the cache. |
| `-b FILE` | Path of `FBuild.exe`. |
| `-g` | Write the file and stop. |
| `-r` | Ask MSBuild for its command lines even when no project has changed. |
| `--light-cache` | With the cache: FASTBuild looks through the headers itself (its `UseLightCache_Experimental`) and doesn't run the compiler for what is in the cache. It can miss a changed header and take an old object: when the header is included through a macro with several definitions, or after a comment on the same line, or in a line continued with a backslash, or when the code only asks `__has_include` for it. |
| `-d LETTER` | A free drive letter that stands for the checkout during the build. FASTBuild's cache only hits where every path is the same, so with it other folders and other machines can share a cache. |
| `-v NAME` | Visual Studio to use: its major version, for instance `18`, or its directory. Default: the newest one installed. |
| `--host NAME` | For programs that run msfastbuild: the output is UTF-8, and the build stops when the Windows event of this name is set. The exit code is then 3. |

A value can follow its option directly. For one that starts with a dash, do it that way: `-a"-dist -ide"`.

## What works

- Projects with different configurations in one solution configuration, as set in the Configuration Manager.
- ClangCl and MSVC projects in the same solution.
- Custom build steps, build events, precompiled headers, assembler files, resource files and manifests, DLLs with import libraries, and solutions made by CMake.
- Distributed builds. The Windows worker of FASTBuild also runs under Wine on Linux.

Each push is tested with Visual Studio 2026 and 2022: source files, headers and custom step inputs of the solutions in [tests](tests) are edited one by one, and Visual Studio must rebuild the same files after msfastbuild as after its own build. Folders, projects and sources with unusual names are tested too. Solutions of other projects (Notepad++, PPSSPP, Dolphin, OpenCV, llama.cpp, SDL, Windows Terminal and more, see [others.yml](.github/workflows/others.yml)) are built by hand and compared with MSBuild's own build: the same files, programs and DLLs of the same size, the same entries in the tracking files. Distributed builds are tested by hand.

## What doesn't

- A compiler call that reads files it doesn't name in its list of includes is left to MSBuild, and so is whatever links its object: C++ modules and the files that import them, `/clr`, `/ZW`, `#import` of a type library, clang's profile and sanitizer lists. Otherwise a stale object could pass as up to date.
- Assembler and MIDL files are built by MSBuild's own tools; their objects still go into FASTBuild's links.
- Projects that set `ForceImportAfterCppTargets` themselves are built by MSBuild alone, as msfastbuild needs that property.
- FASTBuild can use names of files and folders with accents and other letters as long as they are in the language Windows is set to. Otherwise MSBuild builds alone. The same goes for `%1` to `%9` in a name.
- For FASTBuild, object files need names made from the source file's name, with an optional prefix. Others are left to MSBuild.

If a solution doesn't build, please [open an issue](https://github.com/rixnobis/msfastbuild/issues) with the output of msfastbuild and, if you can share it, the project file.

## License

MIT, see [license.txt](license.txt). Copyright of the original: Known Shippable (Yassine Riahi and Liam Flookes).
