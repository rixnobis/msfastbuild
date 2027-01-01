# msfastbuild for Visual Studio (preview)

Builds C++ solutions with [FASTBuild](https://fastbuild.org), without changing them. FASTBuild uses all cores for the whole solution at once and can cache objects and share the work with other machines. Visual Studio finishes the build, so F5 afterwards rebuilds only what you edit.

FASTBuild comes with the extension. Nothing else has to be installed or set up.

![The FASTBuild window after a build of PCSX-Redux](images/window.png)

## Commands

The Build menu gets:

- **Build Solution with FASTBuild**
- **Build Project with FASTBuild**, for the selected project and what it needs. It is also in the menu of a project in Solution Explorer.
- **Cancel FASTBuild**
- **FASTBuild Window**

With **Before Visual Studio builds** in Tools > Options > FASTBuild, Visual Studio's own Build commands and F5 run FASTBuild first. It is off at the start.

## CMake

FASTBuild needs a solution. When a CMake project is open as a folder, **Build Solution with FASTBuild** shows the command that makes a solution from it.

## The window

A line at the top says what the build is doing: reading the projects, building, waiting for another build. Below it is each job while it runs, one row for each core, with the other machines below. Click a job to see where it ran, how long it took and what the compiler printed. The wheel scrolls, Ctrl+wheel zooms, Shift+wheel and dragging move along the time.

## How it builds

The extension runs [msfastbuild](https://github.com/rixnobis/msfastbuild#getting-started), which asks MSBuild how it would call the compiler and the linker, lets FASTBuild do that, and has MSBuild do the rest and write down what is up to date. The options are the ones Visual Studio uses. Anything FASTBuild can't build, Visual Studio builds.

The first build with FASTBuild compiles everything, also what Visual Studio had already built. FASTBuild's files are in the `.vs` folder beside the solution.

## Options

In Tools > Options > FASTBuild:

- **Use a cache**: compiled objects are kept in the cache folder and used again, for instance after switching branches. The folder only grows, so empty it now and then.
- **Fast look-up**: with the cache, FASTBuild looks through the headers itself and doesn't run the compiler for what is in the cache. It is experimental and can miss a changed header, so an old object comes back: when the header is included through a macro with several definitions, or after a comment on the same line, or in a line continued with a backslash, or when the code only asks `__has_include` for it. Off at the start.
- **Use other machines**: FASTBuild sends work to the machines that run its worker. They find each other through a shared folder. See [FASTBuild's documentation](https://fastbuild.org/docs/features/distribution.html). When none of them is there, the window says so and why. When nothing compiles on one of them, its files are built again without it, and the window names it.
- Another `FBuild.exe`, and more arguments for it.

## Requirements

Visual Studio 2022 or later with the C++ tools, on x64. It is tested with Visual Studio 2026 and 2022.

## Problems

Please [open an issue](https://github.com/rixnobis/msfastbuild/issues) with what the FASTBuild pane of the Output window says.

## Credits

This product uses FASTBuild © 2012-2025 Franta Fulin. msfastbuild was started by Liam Flookes and Yassine Riahi, whose [FASTBuildMonitor](https://github.com/yass007/FASTBuildMonitor) was the first window of this kind. MIT license.
