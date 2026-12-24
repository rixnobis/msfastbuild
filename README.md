![msfastbuild example image](http://liam.flookes.com/msfastbuild.png "msfastbuild example")

*** Archived ***

msfastbuild is a utility to make it easier to use [FASTBuild](https://github.com/fastbuild/fastbuild) with Visual Studio 2015 vcxproj and solution files. The goal is to be able to take advantage of FASTBuild's nifty caching and distribution without needing to hack out a bff file (FASTBuild's build file format) as it can be confusing at first and annoying if it's not your project or you already have everything in your project files.

The bff file it generates can also be a good starting point for a custom made bff file. msfastbuild hashes the Visual Studio projects so it will only regenerate the bff file if things change and can take advantage of FASTBuild's speedy 'nothing to build' checks.

It's a work in progress, but it has been used successfully for many Visual Studio 2015 projects. It runs from the command line, or from inside Visual Studio as an External Tools entry (below).

## This fork

This fork drives the MSBuild and CPPTasks of the newest installed Visual Studio (tested with Visual Studio 2026 / 18, v145 toolset) through MSBuildLocator. It builds with the .NET SDK (`dotnet build -c Release msfastbuild`) and runs on .NET Framework 4.8. Other changes:

- `-o <file.bff>` writes the whole solution into one bff, so FASTBuild schedules every project at once instead of one project after another. Static library references become `.Libraries` dependencies of the executables that reference them.
- Solution configuration mappings (ActiveCfg) are honored per project.
- Tool paths come from the project's ExecutablePath, so the VS 2017+ `Tools\MSVC\<version>\bin\Host*` layout works. ClangCl projects use `clang-cl.exe` with `.CompilerFamily = 'clang-cl'`.
- `/MP` is dropped, relative paths in compiler and linker options are rooted at the project directory, and an ObjectFileName of the form `$(IntDir)prefix_%(Filename).obj` maps to `.CompilerOutputPrefix`.
- `-t` (with `-o`) makes F5 and MSBuild see the FASTBuild as their own build, see "Visual Studio usage".
- `-z` compiles with `/Z7` instead of `/Zi`, which FASTBuild needs to cache an object.
- `-d R` (with `-o` and `-z`) builds the checkout under drive letter R, mapped with `subst`. FASTBuild's cache only hits where all paths are the same; this makes them the same in every folder and on every machine. The mapping stays, as the debug information names it.
- `-v 18` picks a Visual Studio major version. The VSIX is gone.
- With `-o` and `-t`, whatever FASTBuild can't build is left to MSBuild, which runs after it. A project with a custom build step (or MIDL, C++ modules, C++/CLI) goes to MSBuild whole, and so does everything that depends on one that may generate headers. With assembler files or a pre-link event, FASTBuild still compiles the C++ and MSBuild links. The output names each such project and the reason. CMake's own step for running CMake again doesn't count. Without `-t` such a project is an error.
- Targets that NuGet packages add (copying DLLs next to the executable, for instance) are not run.

## Setup

To use msfastbuild you need Visual Studio 2017 or later installed (tested with 2026). MSBuildLocator finds it through vswhere.

You need the [FBuild.exe](http://fastbuild.org/docs/download.html) either somewhere in your path, or to specify where it is using the -b argument on the commandline.

By default msfastbuild passes -dist to FASTBuild. This can be overridden with the -a option.

## Visual Studio usage

Add one External Tools entry per configuration you build (Tools > External Tools > Add):

- Command: the path to `msfastbuild.exe`
- Arguments: `-s "$(SolutionDir)$(SolutionFileName)" -o "$(SolutionDir)fbuild-debug.bff" -t -c Debug -f x64 -a"-dist -ide"`
- Initial directory: `$(SolutionDir)`
- Use Output window: checked

`-ide` makes FASTBuild print errors in the form Visual Studio parses, so they are clickable in the Output window. External Tools has no macro for the active configuration, hence one entry per configuration.

With `-t`, F5 or Build after that finds every project up to date, and after an edit rebuilds only what the edit touches. MSBuild decides this from tracking files that it writes while it runs the tools, so after FASTBuild is done msfastbuild runs MSBuild once with `fbtrack.exe` in place of the compiler, linker, librarian and resource compiler. For each output FASTBuild made, and that is newer than its inputs, `fbtrack` reports what was read and written and leaves the file alone. Anything else goes to the real tool, so MSBuild finishes what FASTBuild did not build. On a solution of 53 projects and 1237 objects this takes about 13 seconds.

Files compiled with a precompiled header go to the real compiler, as FASTBuild does not list what the header includes. `-t` has not been tried with ClangCl or `-u`.

Without `-t`, MSBuild rebuilds everything on F5. To start the debugger on what msfastbuild built instead, set Tools > Options > Projects and Solutions > Build and Run > "On Run, when projects are out of date" to "Never build".

## Command line usage

If you were building say... SDL with the following command line:

`$>msbuild SDL.sln /p:Configuration=Debug;Platform=Win32`

with msfastbuild you would build with:

`$>msfastbuild -s ./SDL.sln -c Debug -f Win32`

To select only one project in the solution and provide different FASTBuild arguments:

`$>msfastbuild -s ./SDL.sln -p ./SDLMain/SDLMain.vcxproj -c Debug -f Win32 -a"-dist -ide"`

## Quirks

Some of these may be addressed as time goes by:

- You need Visual Studio 2015 R3 installed, even if you're building against the 2013 tools. Things requiring 2012 tools do not build correctly. They could build without a huge amount of work, it just hasn't been done.
- Pre-link build events need `-t` (MSBuild runs them and links): I don't see a good way to inject it into the BFF without modifying FASTBuild.
- The "Use Library Dependency Inputs" option for project dependencies is not supported. For the most part everything will still build, but /INCREMENTAL linking will not be as effective if you are changing the libraries frequently.
- The AssemblerListingLocation option for compiling is not supported, remote builders complain.
- The DesigntimePreprocessorDefinitions option for resource compiling is not supported.
- ProfileGuidedDatabase linking option is not supported as it was parsing strangely, and I think may require checking the global solution settings.
- There's a lot of weird vcxproj/solutions doing weird things I'm not handling correctly.

## Buildable projects

Some of these were modified to use VS2015:

- SDL2
- Zlib
- LZ4
- Doom3
- Beegame (which is mine... :))
- Handmade Quake
- Gross middleware
- cocos2d-x, required moving the prelink event to prebuild... which seemed fine, and adjusting some "int/\*bool\*/param" type constructs which preprocess oddly

## No longer being updated or supported.

There remains a lot of room for improvement, however I currently have no current plans (as of November 2022) to update this to support later versions of Visual Studio. There have been many promising forks looking to add support for later versions that interested parties may want to peruse!
