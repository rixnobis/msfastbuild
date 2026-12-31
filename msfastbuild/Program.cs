// Program.cs - builds a Visual Studio solution with FASTBuild or ninja, and lets MSBuild finish.
// Copyright 2016 Liam Flookes and Yassine Riahi
// Available under an MIT license, see license.txt.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using CommandLine;
using CommandLine.Text;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Locator;

namespace msfastbuild
{
	public class Options
	{
		[Option('s', "sln", DefaultValue = "",
		HelpText = "The solution.")]
		public string Solution { get; set; }

		[Option('p', "vcproject", DefaultValue = "",
		HelpText = "One project: with -s that project of the solution and what it needs, otherwise the project by itself.")]
		public string Project { get; set; }

		[Option('c', "config", DefaultValue = "Debug",
		HelpText = "Configuration to build.")]
		public string Config { get; set; }

		[Option('f', "platform", DefaultValue = "x64",
		HelpText = "Platform to build.")]
		public string Platform { get; set; }

		[Option('o', "output", DefaultValue = "",
		HelpText = "The file to write for FASTBuild, or for ninja when the name ends in .ninja. Default: a file in the .vs folder beside the solution.")]
		public string Output { get; set; }

		[Option('a', "fbargs", DefaultValue = "",
		HelpText = "Arguments to pass through to FASTBuild.")]
		public string FBArgs { get; set; }

		[Option('b', "fbpath", DefaultValue = "FBuild.exe",
		HelpText = "Path to FASTBuild's FBuild.exe.")]
		public string FBPath { get; set; }

		[Option('g', "generateonly", DefaultValue = false,
		HelpText = "Write the file and stop.")]
		public bool GenerateOnly { get; set; }

		[Option('r', "regen", DefaultValue = false,
		HelpText = "Ask MSBuild for its command lines even when no project has changed.")]
		public bool AlwaysRegenerate { get; set; }

		[Option('z', "z7", DefaultValue = false,
		HelpText = "Compile with /Z7 where the project asks for /Zi or /ZI, so FASTBuild can cache the objects.")]
		public bool Z7 { get; set; }

		[Option("light-cache", DefaultValue = false,
		HelpText = "With FASTBuild's cache: let it look through the headers itself in place of the compiler. Faster, but it can miss a changed header and take an old object from the cache.")]
		public bool LightCache { get; set; }

		[Option('d', "drive", DefaultValue = "",
		HelpText = "A free drive letter that stands for the checkout during the build. FASTBuild's cache only hits where every path is the same, so with it other folders and other machines can share a cache.")]
		public string Drive { get; set; }

		[Option('v', "vs", DefaultValue = "",
		HelpText = "Visual Studio to use: its major version (e.g. 18) or its directory. Defaults to the newest installed.")]
		public string VSVersion { get; set; }

		[Option("host", DefaultValue = "",
		HelpText = "For programs that run msfastbuild: write UTF-8, and stop the build when the Windows event of this name is set.")]
		public string HostEvent { get; set; }

		// These two used to choose what is now the only way.
		[Option('x', "exact", DefaultValue = false, HelpText = "Has no effect any more.")]
		public bool Exact { get; set; }

		[Option('t', "track", DefaultValue = false, HelpText = "Has no effect any more.")]
		public bool Track { get; set; }

		[HelpOption]
		public string GetUsage()
		{
			return HelpText.AutoBuild(this, (HelpText current) => HelpText.DefaultParsingErrorsHandler(this, current));
		}
	}

	public static class Program
	{
		static string VisualStudio = "";
		static readonly Regex Dist = new Regex(@"(?<!\S)-dist(?!\S)");

		static int Main(string[] Args)
		{
			var O = new Options();
			if (!new Parser().ParseArguments(Args, O) || O.Solution.Length == 0 && O.Project.Length == 0)
			{
				Console.WriteLine(O.GetUsage());
				return 1;
			}
			Host.Start(O.HostEvent);

			var Instances = MSBuildLocator.QueryVisualStudioInstances(VisualStudioInstanceQueryOptions.Default)
				.OrderByDescending(i => i.Version).ToList();
			if (O.VSVersion.Length > 0)
				Instances = Instances.Where(i => i.Version.Major.ToString() == O.VSVersion
					|| string.Equals(i.VisualStudioRootPath.TrimEnd('\\'), O.VSVersion.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)).ToList();
			if (Instances.Count == 0)
			{
				Console.WriteLine("No Visual Studio installation found.");
				return 1;
			}
			Console.WriteLine("Using " + Instances[0].Name + " " + Instances[0].Version + " at " + Instances[0].VisualStudioRootPath);
			MSBuildLocator.RegisterInstance(Instances[0]);
			VisualStudio = Instances[0].VisualStudioRootPath;

			int Result = Build(O);
			if (!Host.Cancelled)
				return Result;
			Console.WriteLine("Cancelled.");
			return Host.CancelledExitCode;
		}

		static int Build(Options O)
		{
			string Target = Path.GetFullPath(O.Solution.Length > 0 ? O.Solution : O.Project);
			if (!File.Exists(Target))
			{
				Console.WriteLine(Target + " doesn't exist.");
				return 1;
			}
			var M = new MSBuild(Path.Combine(VisualStudio, "MSBuild", "Current", "Bin", "amd64", "MSBuild.exe"), Target, O.Config, O.Platform);
			string Output = O.Output.Length > 0 ? Path.GetFullPath(O.Output) : DefaultOutput(Target, O.Config, O.Platform);
			using (var Alone = new Mutex(false, "msfastbuild-" + Name(Output.ToLowerInvariant())))
			{
				if (!Enter(Alone))
				{
					Console.WriteLine("Another msfastbuild builds this. Waiting for it.");
					while (!Enter(Alone))
						if (Host.Cancelled) return Host.CancelledExitCode;
					Console.WriteLine("The other msfastbuild is done.");
				}
				try
				{
					return Run(O, M, Output);
				}
				catch (Exception E) when (!O.GenerateOnly)
				{
					Console.WriteLine("MSBuild builds alone: " + (E is NotSupportedException ? E.Message : E.ToString()));
					return M.Build() ? 0 : 1;
				}
				finally
				{
					Alone.ReleaseMutex();
				}
			}
		}

		// A short name that stands for a text.
		public static string Name(string Text)
		{
			using (var Hash = SHA256.Create())
				return BitConverter.ToString(Hash.ComputeHash(Encoding.UTF8.GetBytes(Text)), 0, 6).Replace("-", "").ToLowerInvariant();
		}

		static bool Enter(Mutex M)
		{
			try { return M.WaitOne(500); }
			catch (AbandonedMutexException) { return true; }
		}

		// Beside Visual Studio's own files about the solution. The extension uses the same name.
		static string DefaultOutput(string Target, string Config, string Platform)
		{
			string Name = Path.GetFileNameWithoutExtension(Target) + "-" + Config + "-" + Platform;
			// Each has a directory, as only one FBuild can run in one.
			return Path.Combine(Path.GetDirectoryName(Target), ".vs", "msfastbuild", Regex.Replace(Name, @"[^\w.-]", "_"), "build.bff");
		}

		[MethodImpl(MethodImplOptions.NoInlining)] // MSBuild's types are only there after RegisterInstance.
		static int Run(Options O, MSBuild M, string Output)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(Output));
			// Neither does the tracker of MSBuild get such a name through to the tools fbtrack starts.
			if (!BffWriter.IsAnsi(M.Target) || !BffWriter.IsAnsi(Output))
				throw new NotSupportedException("FASTBuild can only use names in the code page of this Windows, " + Encoding.Default.WebName);
			string One = O.Solution.Length == 0 || O.Project.Length == 0 ? null : Path.GetFullPath(O.Project);
			if (One != null && (M.OnlyProject = SolutionTarget(M.Target, One)) == null)
			{
				Console.WriteLine(One + " is not in " + M.Target + ".");
				return 1;
			}

			// Asked while MSBuild works, so it costs no time.
			Task Asking = O.GenerateOnly || !Dist.IsMatch(O.FBArgs) || Output.EndsWith(".ninja", StringComparison.OrdinalIgnoreCase) ? null : Helpers.Start(O.FBPath, Console.WriteLine);
			var Times = new List<string>();
			var Clock = Stopwatch.StartNew();
			Action<string> Took = What => { Times.Add(What + " " + Clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s"); Clock.Restart(); };

			string Calls = Output + ".calls";
			string Settings = O.Config + "|" + O.Platform + "|" + M.Target + "|" + M.Exe + "|" + File.GetLastWriteTimeUtc(Assembly.GetExecutingAssembly().Location).Ticks;
			string Changed;
			if (!Record.StillValid(Calls, Settings, out Changed) || O.AlwaysRegenerate)
			{
				if (O.AlwaysRegenerate) Changed = null;
				if (Directory.Exists(Calls))
					Directory.Delete(Calls, true);
				Directory.CreateDirectory(Calls);
				Console.WriteLine("Asking MSBuild for its command lines" + (Changed == null ? "" : ", as this has changed: " + Changed));
				MSBuild.WriteTargets(Output + ".record.targets", Record.Targets);
				// A step that fails here gets its second chance in the last pass, and the calls after it are asked for again next time.
				bool Complete = M.Record(Calls, Output + ".record.targets");
				if (!Host.Cancelled)
					Record.SaveInputs(Calls, Settings, M, Complete);
				M.EventsDone = Complete;
			}
			else if (!O.GenerateOnly)
			{
				List<string[]> Events = Record.Events(Calls);
				if (Events.Count > 0 && One == null) M.EventsDone = M.RunEvents(Events, Output + ".events.proj");
			}
			if (Host.Cancelled)
				return Host.CancelledExitCode;
			Took("command lines");
			Track.Imports = Output + ".imports.txt";
			if (O.AlwaysRegenerate) File.Delete(Track.Imports);
			Plan P = Record.Read(Calls, O.Z7);
			Func<Step, bool> Wanted = One == null ? s => true : Record.StepsOf(Calls, One, P);

			// When this program is killed, the next one has to know what was built since then.
			string Unfinished = Output + ".unfinished";
			DateTime Start = File.Exists(Unfinished) ? File.GetLastWriteTimeUtc(Unfinished) : DateTime.UtcNow, Now = DateTime.UtcNow;
			if (!O.GenerateOnly && !File.Exists(Unfinished))
				File.WriteAllText(Unfinished, "");
			string Manifest;
			Record.RunFirst(P, Output, MSBuild.StandIns());
			string FirstEnv = Output + ".env";
			File.Delete(FirstEnv); // It has everything in it, passwords too, so it is never left lying around.
			if (!O.GenerateOnly && P.Steps.Any(s => s.Before != null))
				File.WriteAllLines(FirstEnv, Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().Select(e => e.Key + "=" + e.Value));
			try
			{
				if (Output.EndsWith(".ninja", StringComparison.OrdinalIgnoreCase))
					Manifest = RunNinja(O, P, Output, One != null, Wanted);
				else
					Manifest = RunFastBuild(O, P, Output, One != null, Wanted);
			}
			finally { File.Delete(FirstEnv); }
			M.EventsRan = P.Steps.Where(s => s.Before != null && File.Exists(s.Before + ".done")).Select(s => s.Project).ToList();
			if (O.GenerateOnly)
				return 0;
			// MSBuild looks for the object. If only that is left, it would compile everything against a header that isn't there.
			foreach (Step S in P.Steps.Where(s => s.Kind == StepKind.Precompile && !File.Exists(s.Precompiled) && File.Exists(s.Output)))
				File.Delete(S.Output);
			Record.ForgetCommands(Calls, P, Start, Manifest);
			File.Delete(Unfinished);
			// An event may have run a program that is only now up to date.
			M.EventsDone &= !Record.OtherPrograms(Calls, P, Start);
			if (Host.Cancelled)
			{
				Host.RemoveUnfinished(P.Steps, Now);
				return Host.CancelledExitCode;
			}
			Took("build");
			bool Good = M.Build(Manifest);
			if (Good && One == null) Record.SaveOutputs(Calls, P);
			Took("MSBuild");
			if (Asking != null) Asking.Wait(10000);
			Console.WriteLine("Time: " + string.Join(", ", Times));
			return Good ? 0 : 1;
		}

		// Both return the list of what they built, for the last pass, or null when there is none.

		static string RunFastBuild(Options O, Plan P, string Output, bool Some, Func<Step, bool> Wanted)
		{
			int Before = P.Steps.Count;
			P.Steps.RemoveAll(s =>
			{
				if (BffWriter.CanWrite(s, P)) return false;
				P.Left.UnionWith(s.Outputs);
				return true;
			});
			if (P.Steps.Count < Before)
				P.Settle();
			P.Report();
			if (P.Steps.Count == 0)
				return null;
			var Writer = new BffWriter { LightCache = O.LightCache };
			if (O.Drive.Length > 0)
				DriveMap.Mount(O.Drive, Output);
			string Bff = DriveMap.ToDrive(Writer.Write(P), BffWriter.Escape);
			// Unchanged text keeps its time, or FASTBuild would read it again.
			if (!File.Exists(Output) || File.ReadAllText(Output, BffWriter.Ansi) != Bff)
				File.WriteAllText(Output, Bff, BffWriter.Ansi);
			if (O.GenerateOnly)
				return null;
			// The file always holds the whole solution, or FASTBuild would forget what it knows about the other projects.
			var Nodes = Some ? Writer.NodesOf(P.Steps.Where(Wanted)).ToList() : new List<string> { "all" };
			if (Nodes.Count == 0)
				return null;
			// An error stops nothing: MSBuild builds what is missing and reports what is really wrong.
			Action<string, string> Run = (Args, Workers) =>
			{
				var Info = new ProcessStartInfo(O.FBPath, "-config \"" + Output + "\" -nostoponerror " + Args + " " + string.Join(" ", Nodes));
				Info.UseShellExecute = false;
				Info.WorkingDirectory = Path.GetDirectoryName(Output);
				if (Workers != null) Info.EnvironmentVariables["FASTBUILD_WORKERS"] = Workers;
				// Names of included files can have accents when nothing in the .bff has.
				Host.Run(Info, BffWriter.Ansi, Bff.Any(c => c > 127) ? Console.WriteLine : (Action<string>)null);
			};
			try
			{
				bool Others = Dist.IsMatch(O.FBArgs);
				DateTime Start = DateTime.UtcNow;
				string Arguments = Others && !Regex.IsMatch(O.FBArgs, @"(?<!\S)-monitor(?!\S)") ? O.FBArgs + " -monitor" : O.FBArgs;
				Run(Arguments, null);
				if (Others && !Host.Cancelled) BuildWithout(Machine.ReadLog(Start), Arguments, Run);
			}
			catch (System.ComponentModel.Win32Exception E)
			{
				Console.WriteLine("Can't run " + O.FBPath + ", so MSBuild builds alone: " + E.Message);
				return null;
			}
			return Host.Cancelled ? null : Track.WriteManifest(P, O.FBPath, Output);
		}

		// What only failed on a broken machine is built again without it.
		static void BuildWithout(List<Machine> All, string Arguments, Action<string, string> Run)
		{
			List<Machine> Broken = Machine.Broken(All);
			if (Broken.Count == 0) return;
			foreach (Machine M in Broken)
				Console.WriteLine("Machine " + M.Name + " failed " + M.Failed.Count + " of its " + M.Jobs + " jobs, the first with: " + M.Said + ". They are built again without it.");
			string[] Good = All.Except(Broken).Where(m => m.Name != Machine.Local && m.Jobs > m.Failed.Count).Select(m => m.Name).ToArray();
			DateTime Start = DateTime.UtcNow;
			Run(Good.Length > 0 ? Arguments : Dist.Replace(Arguments, ""), string.Join(";", Good));
			if (Host.Cancelled) return;
			var Again = new HashSet<string>(Machine.ReadLog(Start).SelectMany(m => m.Failed), StringComparer.OrdinalIgnoreCase);
			foreach (Machine M in Broken)
				Console.WriteLine("Machine " + M.Name + (M.Failed.Count(Again.Contains) * 2 > M.Failed.Count ? " was right: they fail elsewhere too." : " was left out. Please look at its compiler."));
		}

		static string RunNinja(Options O, Plan P, string Output, bool Some, Func<Step, bool> Wanted)
		{
			P.Report();
			List<Step> Targets = P.Steps.Where(Wanted).ToList();
			if (Targets.Count == 0)
				return null;
			string Ninja = Path.Combine(VisualStudio, "Common7", "IDE", "CommonExtensions", "Microsoft", "CMake", "Ninja", "ninja.exe");
			Step Compile = P.Steps.FirstOrDefault(s => s.Kind <= StepKind.Compile);
			if (Compile != null && !NinjaWriter.IsUnderstood(Compile, Output + ".d"))
				throw new NotSupportedException("ninja needs a compiler that can speak English, with the English language pack of Visual Studio");
			// ninja takes everything with such a name for a part of Windows or Visual Studio, and forgets that it was included.
			if (P.Steps.Any(s => s.Kind <= StepKind.Compile && new[] { "program files", "microsoft visual studio" }.Any(n => s.Inputs[0].IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)))
				throw new NotSupportedException("ninja doesn't look after headers in folders with \"Program Files\" or \"Microsoft Visual Studio\" in their name");
			NinjaWriter.Write(P, Output, Ninja);
			if (O.GenerateOnly)
				return null;
			// -k 0: errors stop nothing, as above.
			NinjaWriter.Run(Ninja, "-k 0 -f \"" + Output + "\"" + (Some ? string.Concat(Targets.Select(s => " \"" + s.Output + "\"")) : ""), Console.WriteLine);
			return Host.Cancelled ? null : Track.WriteManifest(P, NinjaWriter.Includes(Ninja, Output), Output);
		}

		// How MSBuild names a project of a solution: with its solution folders, and without the characters that mean something to it.
		static string SolutionTarget(string Solution, string Project)
		{
			SolutionFile Sln = SolutionFile.Parse(Solution);
			ProjectInSolution P = Sln.ProjectsInOrder.FirstOrDefault(p => p.ProjectType != SolutionProjectType.SolutionFolder && string.Equals(Path.GetFullPath(p.AbsolutePath), Project, StringComparison.OrdinalIgnoreCase));
			if (P == null) return null;
			// MSBuild's own method, as it hides the folders of a .slnx.
			MethodInfo Unique = typeof(ProjectInSolution).GetMethod("GetUniqueProjectName", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
			if (Unique != null) return (string)Unique.Invoke(P, null);
			string Name = P.ProjectName;
			while (P.ParentProjectGuid != null && Sln.ProjectsByGuid.TryGetValue(P.ParentProjectGuid, out P))
				Name = P.ProjectName + "\\" + Name;
			return string.Concat(Name.Select(c => "%$@;.()'".IndexOf(c) < 0 ? c : '_'));
		}
	}
}
