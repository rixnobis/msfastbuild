// Record.cs - asks MSBuild for its command lines and makes a Plan of them.
//
// MSBuild runs over the solution once with fbtrack.exe in place of the tools. fbtrack writes down how it was called and does
// nothing else, so custom build steps, generated headers, property sheets and item types msfastbuild has never heard of are
// MSBuild's business, and the options are the ones it uses. What can't be expressed as a Step is left out; MSBuild builds it
// in its last pass.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace msfastbuild
{
	public static class Record
	{
		class Call
		{
			public string Tool = "", Real = "", Cwd = "", Id = "";
			public readonly List<string> Env = new List<string>();
			public readonly List<string> Args = new List<string>();
		}

		// For the recording pass: the four tools are called for every file, up to date or not. Custom steps still run
		// only when they have to, or every build would make every generated header anew: they are tracked as in any build,
		// and only from the first of the four tools on is tracking off.
		public static readonly string Targets = "<Project>\n"
			// Here and not on the command line, where nobody could see any more what the project says.
			+ "  <PropertyGroup>\n    <MsfastbuildPreLinkUse>$(PreLinkEventUseInBuild)</MsfastbuildPreLinkUse>\n    <PreLinkEventUseInBuild>false</PreLinkEventUseInBuild>\n  </PropertyGroup>\n" + string.Concat(new[] { "ClCompile", "ResourceCompile", "Link", "Lib" }.Select(i =>
			"  <Target Name=\"MsfastbuildRecord" + i + "\" BeforeTargets=\"" + i + "\">\n    <PropertyGroup><TrackFileAccess>false</TrackFileAccess><Link_MinimalRebuildFromTracking>false</Link_MinimalRebuildFromTracking></PropertyGroup>\n    <ItemGroup Condition=\"'@(" + i + ")' != ''\">\n      <" + i + "><MinimalRebuildFromTracking>false</MinimalRebuildFromTracking></" + i + ">\n    </ItemGroup>\n  </Target>\n"))
			// MSBuild builds everything again after a change of toolset, by what this file said the last time. The last pass wants to see that.
			+ "  <Target Name=\"MsfastbuildRecordState\" AfterTargets=\"InitializeBuildStatus\">\n    <WriteLinesToFile File=\"$(LastBuildState)\" Lines=\"@(_ReadProjectStateLine)\" Overwrite=\"true\" Condition=\"'@(_ReadProjectStateLine)' != ''\" />\n    <Delete Files=\"$(LastBuildState)\" Condition=\"'@(_ReadProjectStateLine)' == ''\" />\n  </Target>\n"
			// Nothing is built yet. Should it stay that way, Visual Studio must not take this for a finished build.
			+ "  <Target Name=\"MsfastbuildRecordUnfinished\" AfterTargets=\"FinalizeBuildStatus\">\n    <Touch Files=\"$(LastBuildUnsuccessful)\" AlwaysCreate=\"true\" Condition=\"'$(LastBuildUnsuccessful)' != ''\" />\n  </Target>\n"
			// MSBuild leaves out of its tracking files what is in these directories.
			+ "  <Target Name=\"MsfastbuildRecordExcluded\" BeforeTargets=\"ClCompile\">\n    <WriteLinesToFile File=\"$(MSFB_CALLS)\\$([MSBuild]::StableStringHash('$(MSBuildProjectFullPath)')).out\" Overwrite=\"true\" Lines=\"$([MSBuild]::Escape('$(ExcludePath)'))\" />\n  </Target>\n"
			// Pre-build events may write headers, so they have to run before every build.
			+ "  <Target Name=\"MsfastbuildRecordEvents\" AfterTargets=\"PreBuildEvent\" Condition=\"'$(PreBuildEventUseInBuild)' != 'false'\">\n    <WriteLinesToFile File=\"$(MSFB_CALLS)\\$([MSBuild]::StableStringHash('$(MSBuildProjectFullPath)')).event\" Overwrite=\"true\" Lines=\"$(MSBuildProjectFullPath)|$(Configuration)|$(Platform)\" Condition=\"'%(PreBuildEvent.Command)' != ''\" />\n  </Target>\n"
			// Pre-link events read the objects and may write what the linker reads, so they become a part of the link.
			+ "  <Target Name=\"MsfastbuildRecordPreLink\" BeforeTargets=\"Link;Lib\" Condition=\"'$(MsfastbuildPreLinkUse)' != 'false'\">\n    <PropertyGroup><MsfastbuildPreLink>%(PreLinkEvent.Command)</MsfastbuildPreLink></PropertyGroup>\n    <WriteLinesToFile File=\"$(MSFB_CALLS)\\$([MSBuild]::StableStringHash('$(MSBuildProjectFullPath)')).prelink\" Overwrite=\"true\" Lines=\"$(MSBuildProjectFullPath)|$(TargetPath)|$(Configuration)|$(Platform);$([MSBuild]::Escape('$(MsfastbuildPreLink)'))\" Condition=\"'$(MsfastbuildPreLink)' != ''\" />\n  </Target>\n"
			// What comes after the link wants a program that isn't there yet: the manifest tool, a custom build step, regsvr32, vcpkg.
			+ "  <Target Name=\"MsfastbuildRecordLinked\" AfterTargets=\"Link\">\n    <PropertyGroup><LinkSkippedExecution>true</LinkSkippedExecution><VcpkgApplocalDeps>false</VcpkgApplocalDeps></PropertyGroup>\n    <ItemGroup><Manifest Remove=\"@(Manifest)\" /><CustomBuildStep Remove=\"@(CustomBuildStep)\" /><XdcMake Remove=\"@(XdcMake)\" /><BscMake Remove=\"@(BscMake)\" /></ItemGroup>\n  </Target>\n"
			+ "  <Target Name=\"MsfastbuildRecordArchived\" AfterTargets=\"Lib\" Condition=\"'$(ConfigurationType)' == 'StaticLibrary'\">\n    <ItemGroup><CustomBuildStep Remove=\"@(CustomBuildStep)\" /><XdcMake Remove=\"@(XdcMake)\" /><BscMake Remove=\"@(BscMake)\" /></ItemGroup>\n  </Target>\n"
			// A step set to run after Link or Lib would come before these two.
			+ "  <PropertyGroup>\n    <CustomBuildAfterTargets Condition=\"'$(CustomBuildAfterTargets)' == 'Link'\">MsfastbuildRecordLinked</CustomBuildAfterTargets>\n    <CustomBuildAfterTargets Condition=\"'$(CustomBuildAfterTargets)' == 'Lib'\">MsfastbuildRecordArchived</CustomBuildAfterTargets>\n  </PropertyGroup>\n"
			// What the calls depend on, for StillValid.
			+ "  <Target Name=\"MsfastbuildRecordInputs\" BeforeTargets=\"PrepareForBuild\">\n    <WriteLinesToFile File=\"$(MSFB_CALLS)\\$([MSBuild]::StableStringHash('$(MSBuildProjectFullPath)')).in\" Overwrite=\"true\""
			+ " Lines=\"P|$(MSBuildProjectFullPath)|$(Configuration)|$(Platform)|$(TargetPath)|$([System.IO.Path]::Combine('$(MSBuildProjectDirectory)', '$(IntDir)'))|$([System.IO.Path]::Combine('$(MSBuildProjectDirectory)', '$(TLogLocation)'));@(CustomBuild->'%(FullPath)');@(CustomBuild->'%(AdditionalInputs)')\" />\n  </Target>\n</Project>\n";

		// Commands around the link want its result, and there is none yet.
		public const string Properties = " /p:PostBuildEventUseInBuild=false";

		// The calls stay the same until a project, something it imports or the input of a custom step changes.
		public static bool StillValid(string Dir, string Settings, out string Changed)
		{
			Changed = null;
			string Name = Path.Combine(Dir, "inputs.txt");
			if (!File.Exists(Name)) return false;
			string[] Lines = File.ReadAllLines(Name);
			if (Lines[0] != Settings) { Changed = "msfastbuild or Visual Studio"; return false; }
			Changed = Lines.Skip(1).Where(l => l != Stamp(l.Substring(l.IndexOf('|') + 1))).Select(l => l.Substring(l.IndexOf('|') + 1)).FirstOrDefault();
			return Changed == null;
		}

		// The project, configuration and platform of each pre-build event.
		public static List<string[]> Events(string Dir)
		{
			return Directory.GetFiles(Dir, "*.event").Select(f => File.ReadLines(f).First().Split('|')).ToList();
		}

		static string Stamp(string Name)
		{
			return (File.Exists(Name) ? File.GetLastWriteTimeUtc(Name).Ticks : 0) + "|" + Name;
		}

		// Custom steps can read what the build makes: a program of the same solution, a precompiled header. The last pass has
		// just run these steps, so that is no reason to ask again.
		public static void SaveOutputs(string Dir, Plan P)
		{
			string Name = Path.Combine(Dir, "inputs.txt");
			if (!File.Exists(Name)) return;
			var Made = new HashSet<string>(P.Steps.SelectMany(s => s.Outputs).Concat(P.Left).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
			string[] Lines = File.ReadAllLines(Name);
			for (int I = 1; I < Lines.Length; I++)
			{
				string File_ = Lines[I].Substring(Lines[I].IndexOf('|') + 1);
				if (Made.Contains(File_)) Lines[I] = Stamp(File_);
			}
			File.WriteAllLines(Name, Lines);
		}

		public static void SaveInputs(string Dir, string Settings, MSBuild M, bool Complete)
		{
			var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { M.Target };
			foreach (string List in Directory.GetFiles(Dir, "*.in"))
			{
				string Project = null;
				foreach (string Line in File.ReadAllLines(List).SelectMany(l => l.StartsWith("P|") ? new[] { l } : l.Split(';')))
				{
					string[] P = Line.Split('|');
					if (P[0] == "P")
					{
						Project = P[1];
						Names.UnionWith(M.ImportsOf(P[1], P[2], P[3]));
						// These are imported as soon as somebody makes one.
						for (string Up = Path.GetDirectoryName(P[1]); Up != null; Up = Path.GetDirectoryName(Up))
							foreach (string Kind in new[] { "Directory.Build.props", "Directory.Build.targets" }) Names.Add(Path.Combine(Up, Kind));
					}
					else if (Line.Length > 0 && Project != null)
						try { Names.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Project), Line))); }
						catch (Exception E) when (E is ArgumentException || E is NotSupportedException || E is PathTooLongException) { } // No file name, so no file.
				}
			}
			if (Complete)
				File.WriteAllLines(Path.Combine(Dir, "inputs.txt"), new[] { Settings }.Concat(Names.Select(Stamp)));
		}

		// MSBuild only calls the compiler for what is out of date, and an object FASTBuild just made is not. Its tracking files
		// would never hear of an #include that is new. Without this file it calls the compiler for the whole project, which takes a
		// while with many sources, so only when there is something new.
		public static void ForgetCommands(string Dir, Plan P, DateTime Start, string Manifest)
		{
			Dictionary<string, List<string>> Read = Manifest == null ? null : Track.ReadManifest(Manifest);
			var New = P.Steps.Where(s => s.Kind <= StepKind.Compile && File.Exists(s.Output) && File.GetLastWriteTimeUtc(s.Output) >= Start).ToList();
			string[] AllObjects = Directory.GetFiles(Dir, "*.in").Select(f => Path.GetFullPath(File.ReadLines(f).First().Split('|')[5])).ToArray();
			foreach (string List in Directory.GetFiles(Dir, "*.in"))
			{
				string[] L = File.ReadLines(List).First().Split('|');
				string Project = Path.GetDirectoryName(L[1]), Objects = Path.GetFullPath(L[5]), Logs = Path.GetFullPath(L[6]);
				if (!Directory.Exists(Logs)) continue;
				Func<Step, bool> IsHere = s => s.Output.StartsWith(Objects, StringComparison.OrdinalIgnoreCase)
					|| Same(s.Directory, Project) && !AllObjects.Any(o => s.Output.StartsWith(o, StringComparison.OrdinalIgnoreCase));
				List<Step> Here = New.Where(IsHere).ToList();
				if (Here.Count == 0) continue;
				// The tracking files name the source, so they can't tell two objects of one source apart.
				var Sources = new HashSet<string>(Here.Select(s => s.Inputs[0]), StringComparer.OrdinalIgnoreCase);
				bool Twice = P.Steps.Count(s => s.Kind <= StepKind.Compile && IsHere(s) && Sources.Contains(s.Inputs[0])) > Sources.Count;
				if (Read == null || Twice || !IsKnown(Logs, Here, Read, Excluded(Path.ChangeExtension(List, ".out"), Project)))
					foreach (string Name in Directory.GetFiles(Logs, "*.command.1.tlog").Where(IsOfCompiler))
						File.Delete(Name);
			}
		}

		// Whether MSBuild has everything the objects were made from in its tracking files.
		static bool IsKnown(string Logs, List<Step> Objects, Dictionary<string, List<string>> Read, List<string> Left)
		{
			var Known = Objects.ToDictionary(s => s.Inputs[0], s => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase); // by source
			foreach (string Name in Directory.GetFiles(Logs, "*.read.*.tlog").Where(IsOfCompiler))
			{
				var Current = new List<HashSet<string>>();
				foreach (string Line in File.ReadLines(Name))
				{
					HashSet<string> Of;
					if (Line.StartsWith("^"))
						Current = Line.Substring(1).Split('|').Select(s => Known.TryGetValue(s, out Of) ? Of : null).Where(s => s != null).ToList();
					else
						foreach (HashSet<string> C in Current) C.Add(Line);
				}
			}
			return Objects.All(s =>
			{
				List<string> Files;
				return Read.TryGetValue(s.Output, out Files) && Files.All(f => Known[s.Inputs[0]].Contains(f) || Same(f, s.Inputs[0]) || Left.Any(d => f.StartsWith(d, StringComparison.OrdinalIgnoreCase)));
			});
		}

		static List<string> Excluded(string List, string Project)
		{
			var Result = new List<string>();
			if (File.Exists(List))
				foreach (string Name in File.ReadAllLines(List).SelectMany(l => l.Split(';')).Where(d => d.Trim().Length > 0))
					try { Result.Add(Path.GetFullPath(Path.Combine(Project, Name.Trim())).TrimEnd('\\') + "\\"); }
					catch (Exception E) when (E is ArgumentException || E is NotSupportedException || E is PathTooLongException) { }
			return Result;
		}

		// Whether a program was made after the pre-build events ran, other than by the project that has the event.
		public static bool OtherPrograms(string Dir, Plan P, DateTime Start)
		{
			List<string[]> With = Events(Dir);
			if (With.Count == 0) return false;
			var Own = Directory.GetFiles(Dir, "*.in").Select(f => File.ReadLines(f).First().Split('|')).Where(l => l[4].Length > 0 && With.Any(e => Same(e[0], l[1]))).Select(l => Path.GetFullPath(l[4])).ToList();
			return P.Steps.Any(s => (s.Kind == StepKind.Program || s.Kind == StepKind.Dll) && (With.Count > 1 || !Own.Contains(s.Output, StringComparer.OrdinalIgnoreCase))
				&& File.Exists(s.Output) && File.GetLastWriteTimeUtc(s.Output) >= Start);
		}

		static bool IsOfCompiler(string Log)
		{
			string Tool = Path.GetFileName(Log).Split('.', '-')[0];
			return Same(Tool, "cl") || Same(Tool, "clang");
		}

		static bool Same(string A, string B)
		{
			return string.Equals(A, B, StringComparison.OrdinalIgnoreCase);
		}

		// What one project of the solution makes: its program or library and, when there is none, whatever is in its object directory.
		public static Func<Step, bool> StepsOf(string Dir, string Project, Plan P)
		{
			foreach (string List in Directory.GetFiles(Dir, "*.in"))
			{
				string[] L = File.ReadLines(List).First().Split('|');
				if (!string.Equals(L[1], Project, StringComparison.OrdinalIgnoreCase)) continue;
				string Target = L[4].Length > 0 ? Path.GetFullPath(L[4]) : "", Objects = Path.GetFullPath(L[5]);
				Func<Step, bool> IsTarget = s => !s.Compiles && string.Equals(s.Output, Target, StringComparison.OrdinalIgnoreCase);
				if (P.Steps.Any(IsTarget)) return IsTarget;
				return s => s.Output.StartsWith(Objects, StringComparison.OrdinalIgnoreCase);
			}
			return s => false;
		}

		public static Plan Read(string Dir, bool Z7)
		{
			var P = new Plan();
			foreach (string Name in Directory.GetFiles(Dir, "*.rec").OrderBy(f => f, StringComparer.Ordinal))
			{
				Call C = ReadCall(Name);
				try
				{
					switch (Path.GetFileNameWithoutExtension(C.Tool).ToLowerInvariant())
					{
						case "cl": case "clang-cl": AddCompile(C, Z7, P); break;
						case "rc": case "llvm-rc": AddResource(C, P); break;
						default: AddLink(C, P); break;
					}
				}
				catch (Exception E) when (E is NotSupportedException || E is ArgumentException || E is PathTooLongException)
				{
					P.Skipped.Add(E.Message);
					P.Left.UnionWith(OutputsOf(C));
				}
			}
			// MSBuild works on several projects at once, so the calls come in a different order each time. The files written
			// from this must not change, or everything would be built again.
			P.Steps = P.Steps.OrderBy(s => s.Output, StringComparer.OrdinalIgnoreCase).ToList();
			HashSet<string> Imports = new HashSet<string>(File.Exists(Track.Imports) ? File.ReadAllLines(Track.Imports) : new string[0], StringComparer.OrdinalIgnoreCase);
			foreach (Step S in P.Steps.Where(s => Imports.Contains(s.Output)))
			{
				P.Skipped.Add(S.Output + " imports a type library");
				P.Left.UnionWith(S.Outputs);
			}
			P.Steps.RemoveAll(s => Imports.Contains(s.Output));
			foreach (string Name in Directory.GetFiles(Dir, "*.prelink"))
			{
				string[] Lines = File.ReadAllLines(Name), L = Lines[0].Split('|');
				string Command = string.Join("\r\n", Lines.Skip(1));
				if (Command.Trim().Length == 0) continue;
				Step S = L[1].Length == 0 ? null : P.Steps.FirstOrDefault(s => !s.Compiles && Same(s.Output, Path.GetFullPath(L[1])));
				if (S != null) { S.Before = Command; S.Project = new[] { L[0], L[2], L[3] }; continue; }
				foreach (Step Other in P.Steps.Where(s => !s.Compiles && Same(s.Directory.TrimEnd('\\'), Path.GetDirectoryName(L[0]))).ToList())
				{
					P.Skipped.Add(Other.Output + " may have a pre-link event");
					P.Left.UnionWith(Other.Outputs);
					P.Steps.Remove(Other);
				}
			}
			FindLibraries(P);
			P.Settle();
			return P;
		}

		// Has fbtrack run the pre-link events in front of the linker, just as MSBuild does: with the objects there, and only when
		// something is linked. The environment they expect is in a file for the time of the build.
		public static void RunFirst(Plan P, string Output, string StandIns)
		{
			foreach (Step S in P.Steps.Where(s => s.Before != null))
			{
				string Text = "@echo off\r\n" + (S.Before.Any(c => c > 127) || S.Directory.Any(c => c > 127) ? "chcp 65001 >nul\r\n" : "") + "cd /d \"" + S.Directory.Replace("%", "%%") + "\"\r\nsetlocal\r\nset errorlevel=dummy\r\nset errorlevel=\r\n" + S.Before + "\r\n:VCEnd\r\nexit %errorlevel%\r\n";
				File.Delete((S.Before = Output + ".prelink-" + Program.Name(S.Output.ToLowerInvariant()) + ".cmd") + ".done");
				File.WriteAllText(S.Before, Text, new System.Text.UTF8Encoding(false));
				S.Behind = S.Tool;
				S.Tool = Path.Combine(StandIns, Path.GetFileName(S.Tool));
				S.Environment = S.Environment.Concat(new[] { "MSFB_FIRST=" + S.Before, "MSFB_FIRST_ENV=" + Output + ".env", "MSFB_TOOL=" + S.Behind }).ToList();
			}
		}

		// Where a call of the compiler puts its objects.
		static IEnumerable<string> OutputsOf(Call C)
		{
			var Linked = C.Args.Where(a => IsOption(a)).SelectMany(a => new[] { "OUT:", "IMPLIB:" }.Where(n => string.Compare(a, 1, n, 0, n.Length, StringComparison.OrdinalIgnoreCase) == 0).Select(n => a.Substring(1 + n.Length).Trim('"'))).ToList();
			if (Linked.Count > 0) return Linked.Where(n => n.IndexOfAny(Path.GetInvalidPathChars()) < 0).Select(n => Rooted(C, n)).ToList();
			string Fo = C.Args.Where(a => Is(a, "Fo")).Select(a => After(a, "Fo")).LastOrDefault() ?? "";
			if (Fo.Length > 0 && !Fo.EndsWith("\\") && !Fo.EndsWith("/")) return new[] { Rooted(C, Fo) };
			return C.Args.Where(a => !IsOption(a) && a.IndexOfAny(Path.GetInvalidPathChars()) < 0 && a.LastIndexOf(':') <= 1).Select(a => Rooted(C, Fo + Path.GetFileNameWithoutExtension(a) + ".obj")).ToList();
		}

		static Call ReadCall(string Name)
		{
			var C = new Call();
			foreach (string Line in File.ReadAllLines(Name))
			{
				int Tab = Line.IndexOf('\t');
				string Value = Line.Substring(Tab + 1);
				switch (Line.Substring(0, Tab))
				{
					case "tool": C.Tool = Value; break;
					case "real": C.Real = Value; break;
					case "cwd": C.Cwd = Value; break;
					case "call": C.Id = Value; break;
					case "env": C.Env.Add(Value); break;
					case "arg": C.Args.Add(Value); break;
				}
			}
			return C;
		}

		static Step NewStep(Call C, StepKind Kind)
		{
			return new Step { Kind = Kind, Tool = C.Real, Directory = C.Cwd, Environment = C.Env.Select(e => RootedList(C, e)).ToList(), Call = C.Id };
		}

		public static readonly string[] Lists = { "INCLUDE", "EXTERNAL_INCLUDE", "LIB", "LIBPATH" };

		// "Include directories" of a project may be relative to it, and nothing runs in its directory here.
		static string RootedList(Call C, string Variable)
		{
			int At = Variable.IndexOf('=');
			if (!Lists.Contains(Variable.Substring(0, At))) return Variable;
			return Variable.Substring(0, At + 1) + string.Join(";", Variable.Substring(At + 1).Split(';').Where(d => d.Trim().Length > 0).Select(d =>
			{
				try { return Path.GetFullPath(Path.Combine(C.Cwd, d.Trim().Trim('"'))); }
				catch (Exception E) when (E is ArgumentException || E is NotSupportedException || E is PathTooLongException) { return d; }
			}));
		}

		static string Rooted(Call C, string Name)
		{
			return Path.GetFullPath(Path.Combine(C.Cwd, Name.Replace('/', '\\')));
		}

		static bool IsOption(string Arg)
		{
			return Arg.Length > 1 && (Arg[0] == '/' || Arg[0] == '-');
		}

		static bool Is(string Arg, string Name)
		{
			return IsOption(Arg) && string.CompareOrdinal(Arg, 1, Name, 0, Name.Length) == 0;
		}

		static string After(string Arg, string Name)
		{
			return Arg.Substring(1 + Name.Length).TrimStart(':').Trim('"');
		}

		// cl's options with a path, joined to it or as the next argument. Longer names first.
		static readonly string[] ClPaths = { "external:I", "ifcOutput", "ifcSearchDir", "sourceDependencies:directives", "sourceDependencies", "doc", "imsvc", "AI", "FI", "FU", "Fd", "Fp", "Fa", "FR", "Fr", "Fm", "Fe", "Fi", "I", "analyze:log" };

		static readonly Regex LogForm = new Regex(@"^.analyze:log:?(format|includesuppressed|compilerwarnings)");

		static readonly string[] Left = { "interface", "internalPartition", "exportHeader", "reference", "headerUnit", "ifcSearchDir", "ifcMap", "stdIfcDir", "clr", "ZW", "fprofile-use", "fprofile-instr-use", "fsanitize-ignorelist", "clang:-fprofile-use", "clang:-fprofile-instr-use", "clang:-fsanitize-ignorelist" };

		static void AddCompile(Call C, bool Z7, Plan P)
		{
			var Options = new List<string>();
			var Files = new List<string>();
			string Fo = "", Fp = null, Forced = null;
			var Reads = new List<string>();
			bool Create = C.Args.Any(a => Is(a, "Yc")), Use = C.Args.Any(a => Is(a, "Yu"));
			// Visual Studio compiles with /Zi after this, and that can't use a precompiled header made with /Z7.
			Z7 = Z7 && !Create && !Use;
			for (int I = 0; I < C.Args.Count; I++)
			{
				string A = C.Args[I];
				if (!IsOption(A)) { Files.Add(Rooted(C, A)); continue; }
				if (Is(A, "Fo")) { Fo = After(A, "Fo"); continue; }
				if (Is(A, "MP") || Is(A, "errorReport") || Is(A, "FS")) continue;
				// What these take from modules and assemblies is in no list of includes, so nobody would see that it is out of date.
				if (Left.Any(n => Is(A, n)))
					throw new NotSupportedException(A + " in " + C.Cwd);
				if (Z7 && A.Length == 3 && (Is(A, "Zi") || Is(A, "ZI"))) A = "/Z7";
				if ((A == "/D" || A == "-D" || A == "/U" || A == "-U") && I + 1 < C.Args.Count) { Options.Add(A); Options.Add(C.Args[++I]); continue; }
				string Rules = new[] { "analyze:external:ruleset", "analyze:ruleset" }.FirstOrDefault(n => Is(A, n) && !Is(A, "analyze:rulesetdirectory"));
				if (Rules != null)
				{
					string Set = After(A, Rules);
					Reads.AddRange(RuleSets(C, Set));
					// The compiler looks for it in these directories. Without them only where it runs, which is somewhere else here.
					Options.Add("/" + Rules + (File.Exists(Rooted(C, Set)) && !C.Args.Any(a => Is(a, "analyze:projectdirectory")) ? Rooted(C, Set) : Set));
					continue;
				}
				string Where = new[] { "analyze:projectdirectory", "analyze:rulesetdirectory" }.FirstOrDefault(n => Is(A, n));
				if (Where != null)
				{
					Options.Add("/" + Where + string.Join(";", After(A, Where).Split(';').Where(d => d.Length > 0).Select(d => Rooted(C, d))));
					continue;
				}
				// One of the project's own may change like any source.
				if (Is(A, "analyze:plugin") && !After(A, "analyze:plugin").StartsWith(Toolset(C.Real), StringComparison.OrdinalIgnoreCase))
					throw new NotSupportedException(A + " in " + C.Cwd);
				string Name = LogForm.IsMatch(A) ? null : ClPaths.FirstOrDefault(n => Is(A, n));
				if (Name == null || Name == "FR" && A.Length == 3) { Options.Add(A); continue; }
				string Value = After(A, Name);
				bool Apart = Value.Length == 0 && I + 1 < C.Args.Count && !Name.StartsWith("F");
				if (Apart) Value = C.Args[++I];
				if (Name == "FI" && !File.Exists(Rooted(C, Value))) { Options.Add(A); continue; } // Found through /I.
				if (Name == "FI" && C.Args.Any(a => (Is(a, "Yc") || Is(a, "Yu")) && Same(After(a, "Yc"), Value)))
				{
					// The compiler compares this name with the one in /Yu, so it has to stay.
					Options.Add(A);
					Forced = Value;
					continue;
				}
				// CMake can write "/external:I" twice in a row, and the compiler then takes the second for a directory.
				if (Value.Length > 0 && !(Apart && IsOption(Value) && Value.LastIndexOf(':') > 1)) Value = Rooted(C, Value);
				if (Name == "Fp") Fp = Value;
				if (Name == "Fd" && Z7 && Value.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) Track.Pdbs[Value] = C.Real;
				string Start = A.Substring(0, 1 + Name.Length) + (A.Length > 1 + Name.Length && A[1 + Name.Length] == ':' ? ":" : "");
				if (Apart) { Options.Add(Start); Options.Add(Value); }
				else Options.Add(Start + Value);
			}
			if (Forced != null)
			{
				// MSBuild's compiler finds it in its working directory, before any other.
				var Dirs = new List<string>();
				for (int I = 0; I < Options.Count; I++)
					foreach (string Name in new[] { "external:I", "I" })
						if (Is(Options[I], Name)) Dirs.Add(After(Options[I], Name).Length > 0 ? After(Options[I], Name) : I + 1 < Options.Count ? Options[I + 1] : C.Cwd);
				Dirs.AddRange(C.Env.Where(e => e.StartsWith("INCLUDE=")).SelectMany(e => RootedList(C, e).Substring(8).Split(';')).Where(d => d.Length > 0));
				string Other = Dirs.Select(d => Path.Combine(d, Forced)).FirstOrDefault(File.Exists);
				if (Other != null && !Same(Path.GetFullPath(Other), Rooted(C, Forced)))
					throw new NotSupportedException(Forced + " in " + C.Cwd + " could be mistaken for " + Other);
				// The last place to look in, so that nothing else in there is found before what was meant.
				int At = C.Env.FindIndex(e => e.StartsWith("INCLUDE="));
				if (At < 0) C.Env.Add("INCLUDE=" + C.Cwd);
				else C.Env[At] += ";" + C.Cwd;
			}
			Options.Add("/FS"); // Every file is compiled by itself, and they share a .pdb.
			foreach (string File_ in Files)
			{
				if (Create && Fp == null)
				{
					P.Skipped.Add(File_ + " makes a precompiled header without /Fp");
					continue;
				}
				Step S = NewStep(C, Create ? StepKind.Precompile : StepKind.Compile);
				string Stem = Path.GetFileNameWithoutExtension(File_);
				S.Options = Options;
				S.Inputs.Add(File_);
				S.Reads = Reads;
				S.Output = Rooted(C, Fo.Length == 0 || Fo.EndsWith("\\") || Fo.EndsWith("/") ? Fo + Stem + ".obj" : Fo);
				S.Precompiled = Create || Use ? Fp : null;
				P.Steps.Add(S);
			}
		}

		// The directory with all of Visual Studio's C++ tools, for this machine and for others.
		static string Toolset(string Tool)
		{
			int At = Tool.IndexOf("\\VC\\Tools\\", StringComparison.OrdinalIgnoreCase);
			return At < 0 ? Path.GetDirectoryName(Tool) + "\\" : Tool.Substring(0, At + 4);
		}

		// A rule set for /analyze and the ones it includes. Where there are several of a name, all of them count.
		static List<string> RuleSets(Call C, string First)
		{
			List<string> Dirs = new[] { "analyze:projectdirectory", "analyze:rulesetdirectory" }.SelectMany(n => C.Args.Where(a => Is(a, n)).SelectMany(a => After(a, n).Split(';'))).Where(d => d.Length > 0).Concat(new[] { C.Cwd }).ToList();
			var Found = new List<string>();
			Action<string, string> Add = null;
			Add = (Name, From) =>
			{
				List<string> Files = Dirs.Concat(new[] { From }).Select(d => Path.GetFullPath(Path.Combine(C.Cwd, d, Name))).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToList();
				if (Files.Count == 0) throw new NotSupportedException("a rule set that isn't there, " + Name + ", in " + C.Cwd);
				foreach (string File_ in Files.Where(f => !Found.Contains(f, StringComparer.OrdinalIgnoreCase)))
				{
					Found.Add(File_);
					try
					{
						using (var Reader = System.Xml.XmlReader.Create(File_, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null }))
							foreach (var Include in System.Xml.Linq.XDocument.Load(Reader).Descendants().Where(e => e.Name.LocalName == "Include").Select(i => i.Attribute("Path")).Where(p => p != null).ToList())
								Add(Environment.ExpandEnvironmentVariables(Include.Value), Path.GetDirectoryName(File_));
					}
					catch (Exception E) when (E is System.Xml.XmlException || E is IOException || E is UnauthorizedAccessException) { throw new NotSupportedException("a rule set nobody can read, " + File_); }
				}
			};
			Add(First, C.Cwd);
			return Found;
		}

		static void AddResource(Call C, Plan P)
		{
			Step S = NewStep(C, StepKind.Resource);
			// rc looks for included files in its working directory first.
			S.Options.Add("/I"); S.Options.Add(C.Cwd);
			for (int I = 0; I < C.Args.Count; I++)
			{
				string A = C.Args[I];
				if (!IsOption(A)) { S.Inputs.Add(Rooted(C, A)); continue; }
				if (Is(A, "fo") || Is(A, "Fo") || Is(A, "FO"))
				{
					string Value = After(A, "fo");
					S.Output = Rooted(C, Value.Length > 0 ? Value : C.Args[++I]);
				}
				else if (Is(A, "I") || Is(A, "i"))
				{
					string Value = After(A, "I");
					S.Options.Add("/I"); S.Options.Add(Rooted(C, Value.Length > 0 ? Value : C.Args[++I]));
				}
				else
				{
					S.Options.Add(A);
					if (A.Length == 2 && "dDuU".IndexOf(A[1]) >= 0 && I + 1 < C.Args.Count) S.Options.Add(C.Args[++I]);
				}
			}
			if (S.Inputs.Count == 0) return;
			if (S.Output == null) S.Output = Path.ChangeExtension(S.Inputs[0], ".res");
			P.Steps.Add(S);
		}

		// What is there and what the build is going to make, by name, as the file system lists it to the linker.
		static IEnumerable<string> Matching(Step S, string Pattern, HashSet<string> Made)
		{
			int At = Pattern.LastIndexOfAny(new[] { '\\', '/' }) + 1;
			string Dir = Path.GetFullPath(Path.Combine(S.Directory, Pattern.Substring(0, At).Replace('/', '\\'))).TrimEnd('\\');
			var Form = new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(Pattern.Substring(At)).Replace("\\*", ".*").Replace("\\?", ".") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
			var Files = Made.Where(f => Same(Path.GetDirectoryName(f), Dir) && Form.IsMatch(Path.GetFileName(f))).Concat(Directory.Exists(Dir) ? Directory.GetFiles(Dir, Pattern.Substring(At)) : new string[0]);
			return Files.Except(S.Outputs, StringComparer.OrdinalIgnoreCase).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
		}

		static readonly string[] LinkPaths = { "OUT:", "IMPLIB:", "PDB:", "PDBSTRIPPED:", "MAP:", "DEF:", "ILK:", "LIBPATH:", "MANIFESTFILE:", "MANIFESTINPUT:", "LTCGOUT:", "PGD:", "NATVIS:", "STUB:", "IDLOUT:", "WINMDFILE:", "SOURCELINK:", "ORDER:@", "DEFARM64NATIVE:", "KEYFILE:", "ASSEMBLYRESOURCE:", "ASSEMBLYLINKRESOURCE:", "ASSEMBLYMODULE:", "WHOLEARCHIVE:", "DEFAULTLIB:" };

		static void AddLink(Call C, Plan P)
		{
			Step S = NewStep(C, Path.GetFileNameWithoutExtension(C.Tool).ToLowerInvariant().Contains("lib") ? StepKind.Library : StepKind.Program);
			foreach (string A in C.Args)
			{
				if (!IsOption(A))
				{
					// Looked up in FindLibraries, when all outputs are known. vcpkg has projects link with ...\lib\*.lib.
					if (A.IndexOfAny(new[] { '*', '?' }) >= 0 && A.Substring(0, A.LastIndexOfAny(new[] { '\\', '/' }) + 1).IndexOfAny(new[] { '*', '?' }) >= 0) throw new NotSupportedException(A + " in " + C.Cwd);
					if (A.IndexOfAny(Path.GetInvalidPathChars()) >= 0) throw new NotSupportedException(A + " in " + C.Cwd);
					else S.Inputs.Add(A);
					continue;
				}
				string Upper = A.ToUpperInvariant();
				if (Upper.StartsWith("/ERRORREPORT")) continue;
				if (Upper == "/WINMD:ONLY" || Upper == "-WINMD:ONLY") throw new NotSupportedException(A + " in " + C.Cwd); // Makes no program.
				if (Upper == "/DLL" || Upper == "-DLL") S.Kind = StepKind.Dll;
				string Name = LinkPaths.FirstOrDefault(n => string.Compare(A, 1, n, 0, n.Length, StringComparison.OrdinalIgnoreCase) == 0);
				// A bare name here is one the linker looks for.
				if (Name == null || (Name == "WHOLEARCHIVE:" || Name == "DEFAULTLIB:") && A.IndexOfAny(new[] { '\\', '/' }, 1) < 0) { S.Options.Add(A); continue; }
				string Value = Rooted(C, A.Substring(1 + Name.Length).Trim('"'));
				if (Name == "OUT:") { S.Output = Value; continue; }
				if (Name == "IMPLIB:") S.ImportLibrary = Value;
				S.Options.Add("/" + Name + Value);
			}
			if (S.Output == null)
				throw new NotSupportedException(C.Tool + " without /OUT in " + C.Cwd);
			if (S.ImportLibrary == null && S.Kind == StepKind.Dll)
				S.ImportLibrary = Path.ChangeExtension(S.Output, ".lib");
			P.Steps.Add(S);
		}

		// The linker looks for a name in its directory and then along /LIBPATH. A file another step makes counts as found.
		static void FindLibraries(Plan P)
		{
			var Made = new HashSet<string>(P.Steps.SelectMany(s => s.Outputs), StringComparer.OrdinalIgnoreCase);
			foreach (Step S in P.Steps.Where(s => !s.Compiles))
			{
				var Dirs = new[] { S.Directory }.Concat(S.Options.Where(o => o.StartsWith("/LIBPATH:")).Select(o => o.Substring(9))).ToList();
				var Names = S.Inputs.SelectMany(n => n.IndexOfAny(new[] { '*', '?' }) < 0 ? new[] { n } : Matching(S, n, Made)).ToList();
				string[] More = S.Environment.Where(e => e.StartsWith("LIB=")).SelectMany(e => e.Substring(4).Split(';')).Where(d => d.Length > 0).ToArray();
				string FirstLibrary = Names.FirstOrDefault(n => n.EndsWith(".lib", StringComparison.OrdinalIgnoreCase));
				S.LibrariesFirst = FirstLibrary != null && !Dirs.Concat(More).Any(d => Made.Contains(Path.GetFullPath(Path.Combine(d, FirstLibrary.Replace('/', '\\')))));
				S.Inputs = new List<string>();
				foreach (string Name in Names)
				{
					var Places = Dirs.Select(d => Path.GetFullPath(Path.Combine(d, Name.Replace('/', '\\')))).ToList();
					// The "library directories" of the project come last, together with those of Visual Studio.
					string Found = Places.FirstOrDefault(p => Made.Contains(p) || File.Exists(p));
					bool Elsewhere = false;
					if (Found == null)
					{
						Found = More.Select(d => Path.Combine(d, Name)).FirstOrDefault(p => Made.Contains(p) || File.Exists(p));
						Elsewhere = Found != null && !Made.Contains(Found);
						if (Elsewhere) Found = null; // The linker finds it by itself.
					}
					if (Found == null && Name.IndexOfAny(new[] { '\\', '/' }) < 0 && (Elsewhere || Name.EndsWith(".lib", StringComparison.OrdinalIgnoreCase)))
						S.SystemLibraries.Add(Name);
					else
						S.Inputs.Add(Found ?? Places[0]);
				}
			}
			// These name a library in an option. It has to be there first.
			foreach (Step S in P.Steps.Where(s => !s.Compiles))
				foreach (string O in S.Options.Where(o => o.StartsWith("/WHOLEARCHIVE:") || o.StartsWith("/DEFAULTLIB:")).Select(o => o.Substring(o.IndexOf(':') + 1)).ToList())
					if (Made.Contains(O) && !S.Inputs.Contains(O, StringComparer.OrdinalIgnoreCase)) S.Inputs.Add(O);
			// The linker is always told where to put an import library, but a program seldom has one.
			var Used = new HashSet<string>(P.Steps.SelectMany(s => s.Inputs), StringComparer.OrdinalIgnoreCase);
			foreach (Step S in P.Steps.Where(s => s.Kind == StepKind.Program && s.ImportLibrary != null && !Used.Contains(s.ImportLibrary)))
				S.ImportLibrary = null;
		}
	}
}
