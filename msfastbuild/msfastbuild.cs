// msfastbuild.cs - Generates and executes a bff file for fastbuild from a .sln or .vcxproj.
// Copyright 2016 Liam Flookes and Yassine Riahi
// Available under an MIT license. See license file on github for details.
using System;
using System.Collections.Generic;
using System.Linq;
using CommandLine;
using CommandLine.Text;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

using Microsoft.Build.Evaluation;
using Microsoft.Build.Construction;
using Microsoft.Build.Utilities;
using Microsoft.Build.Locator;

namespace msfastbuild
{
	public class Options
	{
		[Option('p', "vcproject", DefaultValue = "",
		HelpText = "Path of vcproj to be built. Or name of vcproj if a solution is provided.")]
		public string Project { get; set; }

		[Option('s', "sln", DefaultValue = "",
		HelpText = "sln which contains the vcproj.")]
		public string Solution { get; set; }

		[Option('c', "config", DefaultValue = "Debug",
		HelpText = "Configuration to build.")]
		public string Config { get; set; }

		[Option('f', "platform", DefaultValue = "Win32",
		HelpText = "Platform to build.")]
		public string Platform { get; set; }

		[Option('a', "fbargs", DefaultValue = "-dist",
		HelpText = "Arguments to pass through to FASTBuild.")]
		public string FBArgs { get; set; }

		[Option('g', "generateonly", DefaultValue = false,
		HelpText = "Generate the bff file without calling FASTBuild.")]
		public bool GenerateOnly { get; set; }

		[Option('r', "regen", DefaultValue = false,
		HelpText = "If true, regenerate the bff file even when the project hasn't changed.")]
		public bool AlwaysRegenerate { get; set; }

		[Option('b', "fbpath", DefaultValue = @"FBuild.exe",
		HelpText = "Path to FASTBuild executable.")]
		public string FBPath { get; set; }

		[Option('u', "unity", DefaultValue = false,
		HelpText = "Whether to combine files into a unity step. May substantially improve compilation time, but not all projects are suitable.")]
		public bool UseUnity { get; set; }

		[Option('o', "onebff", DefaultValue = "",
		HelpText = "Write every project into this single bff, so FASTBuild schedules the whole solution at once instead of one project after another.")]
		public string OneBff { get; set; }

		[Option('z', "z7", DefaultValue = false,
		HelpText = "Compile with /Z7 where the project asks for /Zi or /ZI, so FASTBuild can cache the objects.")]
		public bool Z7 { get; set; }

		[Option('t', "track", DefaultValue = false,
		HelpText = "With -o: after the build, run MSBuild over the solution once so it writes its tracking files. The next MSBuild or F5 then rebuilds only what changed.")]
		public bool Track { get; set; }

		[Option('x', "exact", DefaultValue = false,
		HelpText = "With -o: let MSBuild say how it would call the compiler and linker, instead of working that out from the projects, and build that. Includes -t.")]
		public bool Exact { get; set; }

		[Option('d', "drive", DefaultValue = "",
		HelpText = "With -o: a free drive letter that stands for the checkout during the build. FASTBuild's cache only hits where every path is the same, so with it other folders and other machines can share a cache.")]
		public string Drive { get; set; }

		[Option('v', "vs", DefaultValue = "",
		HelpText = "Visual Studio to use: its major version (e.g. 18) or its directory. Defaults to the newest installed.")]
		public string VSVersion { get; set; }

		[Option("host", DefaultValue = "",
		HelpText = "For programs that run msfastbuild: write UTF-8, and stop the build when the Windows event of this name is set.")]
		public string HostEvent { get; set; }

		[HelpOption]
		public string GetUsage()
		{
			return HelpText.AutoBuild(this,(HelpText current) => HelpText.DefaultParsingErrorsHandler(this, current));
		}
	}

	public static class Program
	{
		public static string MSBuildPath = "";
		public static string VisualStudioPath = "";

		static int Main(string[] args)
		{
			Options Opts = new Options();
			Parser parser = new Parser();
			if (!parser.ParseArguments(args, Opts))
			{
				Console.WriteLine(Opts.GetUsage());
				return 1;
			}

			if (Opts.HostEvent.Length > 0)
				Host.Start(Opts.HostEvent);
			var instances = MSBuildLocator.QueryVisualStudioInstances(VisualStudioInstanceQueryOptions.Default)
				.OrderByDescending(i => i.Version).ToList();
			if (!string.IsNullOrEmpty(Opts.VSVersion))
				instances = instances.Where(i => i.Version.Major.ToString() == Opts.VSVersion
					|| string.Equals(i.VisualStudioRootPath.TrimEnd('\\'), Opts.VSVersion.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)).ToList();
			if (!instances.Any())
			{
				Console.WriteLine("No Visual Studio installation found.");
				return 1;
			}
			Console.WriteLine("Using " + instances[0].Name + " " + instances[0].Version + " at " + instances[0].VisualStudioRootPath);
			MSBuildLocator.RegisterInstance(instances[0]);
			VisualStudioPath = instances[0].VisualStudioRootPath;
			MSBuildPath = Path.Combine(instances[0].VisualStudioRootPath, "MSBuild", "Current", "Bin", "amd64", "MSBuild.exe");
			int Result = Start(Opts);
			if (!Host.Cancelled)
				return Result;
			Console.WriteLine("Cancelled.");
			return Host.CancelledExitCode;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		static int Start(Options Opts)
		{
			msfastbuild.CommandLineOptions = Opts;
			return msfastbuild.Run();
		}
	}

	public class msfastbuild
	{
		static public string BFFOutputFilePath = "fbuild.bff";
		static public Options CommandLineOptions = new Options();
		static public MSFBProject CurrentProject;
		static public Assembly CPPTasksAssembly;
		static public string PreBuildBatchFile = "";
		static public string PostBuildBatchFile = "";
		static public string SolutionDir = "";
		static public string SolutionPath = "";
		static public bool HasCompileActions = true;
		static public string VcvarsAll = "";
		static public string VcvarsArch = "x64";

		// Solution configuration mapping: project full path -> project configuration/platform.
		static Dictionary<string, ProjectConfigurationInSolution> SolutionConfigMap =
			new Dictionary<string, ProjectConfigurationInSolution>(StringComparer.OrdinalIgnoreCase);

		public enum BuildType
		{
			Application,
			StaticLib,
			DynamicLib
		}

		static public BuildType BuildOutput = BuildType.Application;

		public class MSFBProject
		{
			public Project Proj;
			public List<MSFBProject> Dependents = new List<MSFBProject>();
			public List<MSFBProject> References = new List<MSFBProject>(); // Every project it needs first, linked or not.
			public List<MSFBProject> LinkReferences = new List<MSFBProject>(); // Those whose library MSBuild links by itself.
			// Those whose library the linker options name, by the name used there. CMake writes all of them that way.
			public Dictionary<string, MSFBProject> NamedLibraries = new Dictionary<string, MSFBProject>(StringComparer.OrdinalIgnoreCase);
			public string LinkNode = ""; // The Library, Executable or DLL node, OutputNode without the steps after it.
			public string MissingReference;
			public Part Part = Part.All;
			public string Reason; // Why Part is not All, null when there is nothing to build either.
			public string AdditionalLinkInputs = "";
			public string NodePrefix = "";
			public string OutputNode = "";
		}

		// Called only after MSBuildLocator has registered: this class's static fields hold MSBuild types.
		[MethodImpl(MethodImplOptions.NoInlining)]
		public static int Run()
		{
			if (string.IsNullOrEmpty(CommandLineOptions.Solution) && string.IsNullOrEmpty(CommandLineOptions.Project))
			{
				Console.WriteLine("No vcxproj or sln provided: nothing to do!");
				Console.WriteLine(CommandLineOptions.GetUsage());
				return 1;
			}

			if (CommandLineOptions.Exact)
				try
				{
					return RunExact();
				}
				catch (Exception E) when (!CommandLineOptions.GenerateOnly)
				{
					Console.WriteLine("msfastbuild failed, so MSBuild builds alone: " + E);
					return Track.RunMSBuild(null, null, null, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform) ? 0 : 1;
				}

			List <string> ProjectsToBuild = new List<string>();
			var SolutionReferences = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
			if (!string.IsNullOrEmpty(CommandLineOptions.Solution) && File.Exists(CommandLineOptions.Solution))
			{
				try
				{
					SolutionPath = Path.GetFullPath(CommandLineOptions.Solution);
					SolutionFile Sln = SolutionFile.Parse(SolutionPath);
					string SolutionConfig = CommandLineOptions.Config + "|" + CommandLineOptions.Platform;
					List<ProjectInSolution> SolutionProjects = Sln.ProjectsInOrder.Where(el => el.ProjectType == SolutionProjectType.KnownToBeMSBuildFormat).ToList();
					foreach (var p in SolutionProjects)
					{
						ProjectConfigurationInSolution pc;
						if (p.ProjectConfigurations.TryGetValue(SolutionConfig, out pc))
							SolutionConfigMap[Path.GetFullPath(p.AbsolutePath)] = pc;
						SolutionReferences[Path.GetFullPath(p.AbsolutePath)] = p.Dependencies.Where(Sln.ProjectsByGuid.ContainsKey)
							.Select(d => Path.GetFullPath(Sln.ProjectsByGuid[d].AbsolutePath)).ToList();
					}
					if (string.IsNullOrEmpty(CommandLineOptions.Project))
					{
						ProjectsToBuild = SolutionProjects
							.Where(p => !SolutionConfigMap.ContainsKey(Path.GetFullPath(p.AbsolutePath)) || SolutionConfigMap[Path.GetFullPath(p.AbsolutePath)].IncludeInBuild)
							.Select(el => el.AbsolutePath).ToList();
					}
					else
					{
						ProjectsToBuild.Add(Path.GetFullPath(CommandLineOptions.Project));
					}

					SolutionDir = Path.GetDirectoryName(SolutionPath);
					SolutionDir = SolutionDir.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
					if(SolutionDir.Last() != Path.AltDirectorySeparatorChar)
						SolutionDir += Path.AltDirectorySeparatorChar;
				}
				catch (Exception e)
				{
					Console.WriteLine("Failed to load input file: " + CommandLineOptions.Solution + ", exception thrown was: " + e.Message);
					return 1;
				}
			}
			else if (!string.IsNullOrEmpty(CommandLineOptions.Project))
			{
				ProjectsToBuild.Add(Path.GetFullPath(CommandLineOptions.Project));
			}

			List<MSFBProject> EvaluatedProjects = new List<MSFBProject>();
			List<string> Unread = new List<string>();

			for (int i=0; i < ProjectsToBuild.Count; ++i)
			{
				if (EvaluateProjectReferences(ProjectsToBuild[i], EvaluatedProjects) == null)
					Unread.Add(Path.GetFileName(ProjectsToBuild[i]));
			}
			foreach (var project in EvaluatedProjects)
			{
				List<string> Needed;
				if (SolutionReferences.TryGetValue(project.Proj.FullPath, out Needed))
					project.References.AddRange(EvaluatedProjects.Where(p => p != project && !project.References.Contains(p) && Needed.Contains(p.Proj.FullPath, StringComparer.OrdinalIgnoreCase)));
			}

			Scope.FindNamedLibraries(EvaluatedProjects);
			EvaluatedProjects = Scope.InBuildOrder(EvaluatedProjects);

			bool OneBff = !string.IsNullOrEmpty(CommandLineOptions.OneBff);
			// Only -t runs MSBuild afterwards. Without it, a project FASTBuild can't build is an error.
			bool CanLeave = OneBff && CommandLineOptions.Track;
			Scope.Decide(EvaluatedProjects);
			for (int i = 0; i < EvaluatedProjects.Count; ++i)
			{
				EvaluatedProjects[i].NodePrefix = OneBff ? string.Format("p{0}_", i) : "";
			}

			StringBuilder Combined = new StringBuilder();
			List<string> AllOutputs = new List<string>();
			CompilerNodes.Clear();

			int ProjectsBuilt = 0;
			int Failures = 0;
			foreach (string Name in Unread)
				Console.WriteLine("Failed to load " + Name + (CanLeave ? ", left to MSBuild." : "."));
			if (!CanLeave)
				Failures += Unread.Count;
			foreach(MSFBProject project in EvaluatedProjects)
			{
				if (project.Part == Part.None && project.Reason == null)
					continue;
				if (project.Part != Part.All && !CanLeave)
				{
					Console.WriteLine("Failed to generate " + Scope.NameOf(project) + ": " + project.Reason + ". With -o and -t, MSBuild builds it.");
					Failures++;
					continue;
				}
				CurrentProject = project;
				if (!string.Equals(Path.GetExtension(project.Proj.FullPath), ".vcxproj", StringComparison.OrdinalIgnoreCase))
					continue;
				Track.Projects.Add(project.Proj.DirectoryPath + "\t" + ProjectDirRooted(project.Proj, project.Proj.GetPropertyValue("TLogLocation")));
				string VCTargetsPath = CurrentProject.Proj.GetPropertyValue("VCTargetsPath");
				if(string.IsNullOrEmpty(VCTargetsPath))
				{
					VCTargetsPath = CurrentProject.Proj.GetPropertyValue("VCTargetsPathActual");
				}
				if(string.IsNullOrEmpty(VCTargetsPath))
				{
					Console.WriteLine("Failed to evaluate VCTargetsPath variable on " + Path.GetFileName(CurrentProject.Proj.FullPath) + ". Is this a supported version of Visual Studio?");
					Failures++;
					continue;
				}
				string BuildDllPath = Path.Combine(VCTargetsPath, "Microsoft.Build.CPPTasks.Common.dll");
				if(!File.Exists(BuildDllPath))
				{
					Console.WriteLine("Failed to find " + BuildDllPath + ". Is this a supported version of Visual Studio?");
					Failures++;
					continue;
				}

				CPPTasksAssembly = Assembly.LoadFrom(BuildDllPath);
				if (CanLeave)
					FindTools(CurrentProject.Proj);
				if (project.Part == Part.None)
					continue;
				string Config = CurrentProject.Proj.GetPropertyValue("Configuration");
				string Platform = CurrentProject.Proj.GetPropertyValue("Platform");
				BFFOutputFilePath = Path.GetDirectoryName(CurrentProject.Proj.FullPath) + "\\" + Path.GetFileName(CurrentProject.Proj.FullPath) + "_" + Config.Replace(" ", "") + "_" + Platform.Replace(" ", "") + ".bff";
				string Bff;
				try
				{
					Bff = GenerateBffFromVcxproj(Config, Platform, OneBff);
				}
				catch (Exception e)
				{
					CurrentProject.OutputNode = "";
					if (CanLeave)
					{
						Scope.GiveUp(CurrentProject, e.Message, EvaluatedProjects);
						continue;
					}
					Console.WriteLine("Failed to generate " + Path.GetFileName(CurrentProject.Proj.FullPath) + ": " + e);
					Failures++;
					continue;
				}

				if (OneBff)
				{
					Combined.Append(Bff);
					if (!string.IsNullOrEmpty(CurrentProject.OutputNode))
						AllOutputs.Add(CurrentProject.OutputNode);
					continue;
				}

				if (!CommandLineOptions.GenerateOnly)
				{
					if (HasCompileActions && !ExecuteBffFile(CurrentProject.Proj.FullPath, BFFOutputFilePath))
						break;
					else
						ProjectsBuilt++;
				}
			}

			if (OneBff)
			{
				BFFOutputFilePath = Path.GetFullPath(CommandLineOptions.OneBff);
				if (CanLeave)
					foreach (var project in EvaluatedProjects.Where(p => p.Reason != null))
						Console.WriteLine((project.Part == Part.Objects ? "MSBuild links " : "MSBuild builds ") + Scope.NameOf(project) + ": " + project.Reason);
				var First = EvaluatedProjects.FirstOrDefault(p => !string.IsNullOrEmpty(p.OutputNode));
				if (First == null)
				{
					Console.WriteLine("There is nothing for FASTBuild to build.");
					if (Failures > 0 || !CanLeave || CommandLineOptions.GenerateOnly)
						return Failures == 0 ? 0 : 1;
					return Track.RunMSBuild(null, null, null, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform) ? 0 : 1;
				}
				StringBuilder Header = new StringBuilder();
				Header.Append(SettingsBlock(First.Proj));
				foreach (var c in CompilerNodes)
					Header.Append(c.Value);
				Header.Append(MkdirsNode(BFFOutputFilePath));
				Combined.Insert(0, Header.ToString());
				Combined.AppendFormat("Alias('all')\n{{\n\t.Targets = {{ {0} }}\n}}\n", string.Join(",", AllOutputs.Select(o => "'" + o + "'")));
				string Bff = Combined.ToString();
				if (!string.IsNullOrEmpty(CommandLineOptions.Drive))
				{
					if (!DriveMap.Mount(CommandLineOptions.Drive, BFFOutputFilePath))
						return 1;
					Bff = DriveMap.ToDrive(Bff, Esc);
				}
				File.WriteAllText(BFFOutputFilePath, Bff);
				Console.WriteLine("Wrote " + BFFOutputFilePath + " for " + EvaluatedProjects.Count(p => !string.IsNullOrEmpty(p.OutputNode)) + "/" + EvaluatedProjects.Count + " projects.");
				if (!CommandLineOptions.GenerateOnly && Failures == 0)
				{
					if (!ExecuteBffFile(BFFOutputFilePath, BFFOutputFilePath))
						return 1;
					if (CommandLineOptions.Track)
						return Track.Run(CommandLineOptions.FBPath, BFFOutputFilePath, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform) ? 0 : 1;
					return 0;
				}
				return Failures == 0 ? 0 : 1;
			}

			Console.WriteLine(ProjectsBuilt + "/" + EvaluatedProjects.Count + " built.");
			return Failures == 0 ? 0 : 1;
		}

		public static IEnumerable<string> ImportsOf(string ProjectPath, string Config, string Platform)
		{
			var Globals = new Dictionary<string, string> { { "Configuration", Config }, { "Platform", Platform } };
			if (SolutionPath.Length > 0)
			{
				Globals["SolutionDir"] = Path.GetDirectoryName(SolutionPath) + "\\";
				Globals["SolutionPath"] = SolutionPath;
			}
			using (var Collection = new ProjectCollection(Globals))
			{
				Project P = Collection.LoadProject(ProjectPath);
				return P.Imports.Select(i => i.ImportedProject.FullPath).Concat(new[] { ProjectPath }).ToList();
			}
		}

		static int RunExact()
		{
			if (string.IsNullOrEmpty(CommandLineOptions.OneBff))
			{
				Console.WriteLine("-x needs -o.");
				return 1;
			}
			if (!string.IsNullOrEmpty(CommandLineOptions.Solution))
				SolutionPath = Path.GetFullPath(CommandLineOptions.Solution);
			BFFOutputFilePath = Path.GetFullPath(CommandLineOptions.OneBff);
			string Calls = BFFOutputFilePath + ".calls";
			string Settings = CommandLineOptions.Config + "|" + CommandLineOptions.Platform + "|" + TrackTarget() + "|" + Program.MSBuildPath + "|" + File.GetLastWriteTimeUtc(Assembly.GetExecutingAssembly().Location).Ticks;
			if (CommandLineOptions.AlwaysRegenerate || !Record.StillValid(Calls, Settings))
			{
				if (Directory.Exists(Calls))
					Directory.Delete(Calls, true);
				Directory.CreateDirectory(Calls);
				Console.WriteLine("Asking MSBuild for its command lines");
				string Targets = BFFOutputFilePath + ".record.targets";
				File.WriteAllText(Targets, Record.Targets);
				// A step that fails here gets its second chance in the last pass, and the calls after it are asked for again next time.
				if (Track.RunMSBuild(null, Calls, Targets, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform))
					Record.SaveInputs(Calls, Settings, TrackTarget());
			}
			if (Host.Cancelled)
				return Host.CancelledExitCode;
			Plan P = Record.Read(Calls, CommandLineOptions.Z7);
			string One = string.IsNullOrEmpty(CommandLineOptions.Solution) || string.IsNullOrEmpty(CommandLineOptions.Project) ? null : Path.GetFullPath(CommandLineOptions.Project);
			if (One != null)
			{
				Track.OnlyProject = SolutionTarget(SolutionPath, One);
				if (Track.OnlyProject == null)
				{
					Console.WriteLine(One + " is not in " + SolutionPath + ".");
					return 1;
				}
			}
			DateTime Start = DateTime.UtcNow;
			if (BFFOutputFilePath.EndsWith(".ninja", StringComparison.OrdinalIgnoreCase))
				return RunNinja(P, One == null ? s => true : Record.StepsOf(Calls, One, P), Start);
			int Before = P.Steps.Count;
			P.Steps.RemoveAll(s => !BffWriter.CanWrite(s, P));
			if (P.Steps.Count < Before)
				P.Settle();
			P.Report();
			if (P.Steps.Count == 0)
				return Track.RunMSBuild(null, null, null, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform) ? 0 : 1;
			var Writer = new BffWriter();
			string Bff = Writer.Write(P);
			if (!string.IsNullOrEmpty(CommandLineOptions.Drive))
			{
				if (!DriveMap.Mount(CommandLineOptions.Drive, BFFOutputFilePath))
					return 1;
				Bff = DriveMap.ToDrive(Bff, BffWriter.Escape);
			}
			foreach (Step S in P.Steps.Where(s => s.Kind == StepKind.Precompile))
				Track.PchObjects[S.Precompiled] = S.Output;
			// Unchanged text keeps its time, or FASTBuild would read it again.
			if (!File.Exists(BFFOutputFilePath) || File.ReadAllText(BFFOutputFilePath) != Bff)
				File.WriteAllText(BFFOutputFilePath, Bff);
			if (CommandLineOptions.GenerateOnly)
				return 0;
			// An error stops nothing: MSBuild builds what is missing and reports what is really wrong.
			if (!CommandLineOptions.FBArgs.Contains("-nostoponerror"))
				CommandLineOptions.FBArgs += " -nostoponerror";
			// The file always holds the whole solution, or FASTBuild would forget what it knows about the other projects.
			var Nodes = One == null ? new List<string> { "all" } : Writer.NodesOf(P.Steps.Where(Record.StepsOf(Calls, One, P))).ToList();
			if (Nodes.Count > 0)
			{
				CommandLineOptions.FBArgs += " " + string.Join(" ", Nodes);
				ExecuteBffFile(BFFOutputFilePath, BFFOutputFilePath);
			}
			if (Host.Cancelled)
				Host.RemoveUnfinished(P.Steps, Start);
			return Track.Run(CommandLineOptions.FBPath, BFFOutputFilePath, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform) ? 0 : 1;
		}

		// How MSBuild names a project of a solution: with its solution folders, and without the characters that mean something to it.
		static string SolutionTarget(string Solution, string Project)
		{
			SolutionFile Sln = SolutionFile.Parse(Solution);
			ProjectInSolution P = Sln.ProjectsInOrder.FirstOrDefault(p => p.ProjectType != SolutionProjectType.SolutionFolder && string.Equals(Path.GetFullPath(p.AbsolutePath), Project, StringComparison.OrdinalIgnoreCase));
			if (P == null) return null;
			string Name = P.ProjectName;
			while (P.ParentProjectGuid != null && Sln.ProjectsByGuid.TryGetValue(P.ParentProjectGuid, out P))
				Name = P.ProjectName + "\\" + Name;
			return " \"/t:" + string.Concat(Name.Select(c => "%$@;.()'".IndexOf(c) < 0 ? c : '_')) + "\"";
		}

		static int RunNinja(Plan P, Func<Step, bool> Wanted, DateTime Start)
		{
			P.Report();
			string Ninja = Path.Combine(Program.VisualStudioPath, "Common7", "IDE", "CommonExtensions", "Microsoft", "CMake", "Ninja", "ninja.exe");
			List<Step> Targets = P.Steps.Where(Wanted).ToList();
			if (Targets.Count > 0)
			{
				NinjaWriter.Write(P, BFFOutputFilePath, Ninja);
				if (CommandLineOptions.GenerateOnly)
					return 0;
				// -k 0: errors stop nothing, as below.
				NinjaWriter.Run(Ninja, "-k 0 -f \"" + BFFOutputFilePath + "\"" + (Track.OnlyProject.Length == 0 ? "" : string.Concat(Targets.Select(s => " \"" + s.Output + "\""))), Console.WriteLine);
				if (Host.Cancelled)
				{
					Host.RemoveUnfinished(P.Steps, Start);
					return Host.CancelledExitCode;
				}
				Track.WriteManifest(P, NinjaWriter.Includes(Ninja, BFFOutputFilePath), BFFOutputFilePath + ".track.txt");
			}
			return Track.RunMSBuild(Targets.Count > 0 ? BFFOutputFilePath + ".track.txt" : null, null, null, Program.MSBuildPath, TrackTarget(), CommandLineOptions.Config, CommandLineOptions.Platform) ? 0 : 1;
		}

		static string TrackTarget()
		{
			return string.IsNullOrEmpty(SolutionPath) ? Path.GetFullPath(CommandLineOptions.Project) : SolutionPath;
		}

		// Adds the project after everything it refers to. Null when it can't be loaded.
		static public MSFBProject EvaluateProjectReferences(string ProjectPath, List<MSFBProject> evaluatedProjects)
		{
			if (!string.IsNullOrEmpty(ProjectPath) && File.Exists(ProjectPath))
			{
				try
				{
					string FullPath = Path.GetFullPath(ProjectPath);
					MSFBProject newProj = evaluatedProjects.Find(elem => string.Equals(elem.Proj.FullPath, FullPath, StringComparison.OrdinalIgnoreCase));
					if (newProj == null)
					{
						var Globals = new Dictionary<string, string>();
						ProjectConfigurationInSolution pc;
						if (SolutionConfigMap.TryGetValue(FullPath, out pc))
						{
							Globals["Configuration"] = pc.ConfigurationName;
							Globals["Platform"] = pc.PlatformName;
						}
						else
						{
							Globals["Configuration"] = CommandLineOptions.Config;
							Globals["Platform"] = CommandLineOptions.Platform;
						}
						if (!string.IsNullOrEmpty(SolutionDir))
						{
							Globals["SolutionDir"] = SolutionDir.Replace('/', '\\');
							Globals["SolutionPath"] = SolutionPath;
							Globals["SolutionFileName"] = Path.GetFileName(SolutionPath);
							Globals["SolutionName"] = Path.GetFileNameWithoutExtension(SolutionPath);
							Globals["SolutionExt"] = Path.GetExtension(SolutionPath);
						}
						ProjectCollection projColl = new ProjectCollection(Globals);
						newProj = new MSFBProject();
						Project proj = projColl.LoadProject(FullPath);

						if (proj != null)
						{
							newProj.Proj = proj;
							var ProjectReferences = proj.Items.Where(elem => elem.ItemType == "ProjectReference");
							foreach (var ProjRef in ProjectReferences)
							{
								MSFBProject Referred = EvaluateProjectReferences(Path.Combine(Path.GetDirectoryName(proj.FullPath), ProjRef.EvaluatedInclude), evaluatedProjects);
								if (Referred == null)
								{
									newProj.MissingReference = ProjRef.EvaluatedInclude;
									continue;
								}
								newProj.References.Add(Referred);
								if (ProjRef.GetMetadataValue("LinkLibraryDependencies") == "true")
									newProj.LinkReferences.Add(Referred);
								if (ProjRef.GetMetadataValue("ReferenceOutputAssembly") == "true" || ProjRef.GetMetadataValue("LinkLibraryDependencies") == "true")
									Referred.Dependents.Add(newProj);
							}
							evaluatedProjects.Add(newProj);
						}
					}
					return newProj;
				}
				catch (Exception e)
				{
					Console.WriteLine("Exception loading project " + ProjectPath + " exception " + e.Message);
				}
			}
			return null;
		}

		static public bool ExecuteBffFile(string ProjectPath, string BffPath)
		{
			string projectDir = Path.GetDirectoryName(ProjectPath) + "\\";

			// Only an environment needs a batch file, and one that is stopped with Ctrl+C asks a question.
			if (VcvarsAll != "")
				File.WriteAllText(projectDir + "fb.bat", "@echo off\n%comspec% /c \"\"" + VcvarsAll + "\" " + VcvarsArch + " && \"" + CommandLineOptions.FBPath + "\" %*\"");

			Console.WriteLine("Building " + Path.GetFileNameWithoutExtension(ProjectPath));

			try
			{
				System.Diagnostics.Process FBProcess = new System.Diagnostics.Process();
				FBProcess.StartInfo.FileName = VcvarsAll == "" ? CommandLineOptions.FBPath : projectDir + "fb.bat";
				FBProcess.StartInfo.Arguments = "-config \"" + BffPath + "\" " + CommandLineOptions.FBArgs;
				FBProcess.StartInfo.RedirectStandardOutput = true;
				FBProcess.StartInfo.UseShellExecute = false;
				FBProcess.StartInfo.WorkingDirectory = projectDir;
				FBProcess.StartInfo.StandardOutputEncoding = Console.OutputEncoding;

				FBProcess.Start();
				while (!FBProcess.StandardOutput.EndOfStream)
				{
					Console.Write(FBProcess.StandardOutput.ReadLine() + "\n");
				}
				FBProcess.WaitForExit();
				return FBProcess.ExitCode == 0;
			}
			catch (Exception e)
			{
				Console.WriteLine("Can't run " + CommandLineOptions.FBPath + ": " + e.Message);
				return false;
			}
		}

		// FASTBuild string escaping: ^ escapes ' " $ and itself.
		static string Esc(string s)
		{
			return s.Replace("^", "^^").Replace("'", "^'").Replace("$", "^$");
		}

		static string Fwd(string s)
		{
			return s.Replace('\\', '/');
		}

		public class ObjectListNode
		{
			string Compiler;
			string CompilerOutputPath;
			string CompilerOutputPrefix;
			string CompilerOptions;
			string CompilerOutputExtension;
			string PrecompiledHeaderString;

			List<string> CompilerInputFiles;

			public ObjectListNode(string InputFile, string InCompiler, string InCompilerOutputPath, string InCompilerOutputPrefix, string InCompilerOptions, string InPrecompiledHeaderString, string InCompilerOutputExtension = "")
			{
				CompilerInputFiles = new List<string>();
				CompilerInputFiles.Add(InputFile);
				Compiler = InCompiler;
				CompilerOutputPath = InCompilerOutputPath;
				CompilerOutputPrefix = InCompilerOutputPrefix;
				CompilerOptions = InCompilerOptions;
				CompilerOutputExtension = InCompilerOutputExtension;
				PrecompiledHeaderString = InPrecompiledHeaderString;
			}

			public bool AddIfMatches(string InputFile, string InCompiler, string InCompilerOutputPath, string InCompilerOutputPrefix, string InCompilerOptions, string InPrecompiledHeaderString)
			{
				if(Compiler == InCompiler && CompilerOutputPath == InCompilerOutputPath && CompilerOutputPrefix == InCompilerOutputPrefix && CompilerOptions == InCompilerOptions && PrecompiledHeaderString == InPrecompiledHeaderString)
				{
					CompilerInputFiles.Add(InputFile);
					return true;
				}
				return false;
			}

			public string ToString(string NodeName)
			{
				bool UsedUnity = false;
				string ResultString = "";
				if(CommandLineOptions.UseUnity && !Compiler.StartsWith("rc") && CompilerInputFiles.Count > 1)
				{
					StringBuilder UnityListString = new StringBuilder(string.Format("Unity('unity_{0}')\n{{\n", NodeName));
					UnityListString.AppendFormat("\t.UnityInputFiles = {{ {0} }}\n", string.Join(",", CompilerInputFiles.ConvertAll(el => string.Format("'{0}'", Esc(el))).ToArray()));
					UnityListString.AppendFormat("\t.UnityOutputPath = '{0}'\n", Esc(CompilerOutputPath));
					UnityListString.AppendFormat("\t.UnityNumFiles = {0}\n", 1 + CompilerInputFiles.Count/10);
					UnityListString.Append("}\n\n");
					UsedUnity = true;
					ResultString = UnityListString.ToString();
				}

				StringBuilder ObjectListString = new StringBuilder(string.Format("ObjectList('{0}')\n{{\n", NodeName));
				ObjectListString.AppendFormat("\t.Compiler = '{0}'\n", Compiler);
				ObjectListString.AppendFormat("\t.CompilerOutputPath = '{0}'\n", Esc(CompilerOutputPath));
				if (!string.IsNullOrEmpty(CompilerOutputPrefix))
				{
					ObjectListString.AppendFormat("\t.CompilerOutputPrefix = '{0}'\n", Esc(CompilerOutputPrefix));
				}
				if(UsedUnity)
				{
					ObjectListString.AppendFormat("\t.CompilerInputUnity = {{ {0} }}\n", string.Format("'unity_{0}'", NodeName));
				}
				else
				{
					ObjectListString.AppendFormat("\t.CompilerInputFiles = {{ {0} }}\n", string.Join(",", CompilerInputFiles.ConvertAll(el => string.Format("'{0}'", Esc(el))).ToArray()));
				}
				ObjectListString.AppendFormat("\t.CompilerOptions = '{0}'\n", Esc(CompilerOptions));
				if (!string.IsNullOrEmpty(CompilerOutputExtension))
				{
					ObjectListString.AppendFormat("\t.CompilerOutputExtension = '{0}'\n", CompilerOutputExtension);
				}
				if (!string.IsNullOrEmpty(PrecompiledHeaderString))
				{
					ObjectListString.Append(PrecompiledHeaderString);
				}
				// cl.exe does not create the directory of /Fd, so every compile waits for mkdirs.
				if (!string.IsNullOrEmpty(PreBuildBatchFile))
				{
					ObjectListString.AppendFormat("\t.PreBuildDependencies = {{ 'mkdirs', '{0}prebuild' }}\n", CurrentProject.NodePrefix);
				}
				else
				{
					ObjectListString.Append("\t.PreBuildDependencies = { 'mkdirs' }\n");
				}
				ObjectListString.Append("}\n\n");
				ResultString += ObjectListString.ToString();
				return ResultString;
			}
		}

		// Compiler() declarations, keyed by executable path, shared by every project of a run.
		static SortedDictionary<string, string> CompilerNodes = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		static Dictionary<string, string> CompilerNodeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		// Finds an executable on the project's evaluated ExecutablePath, which is the search
		// path the MSBuild ToolTasks themselves use.
		static string FindTool(Project P, string Exe)
		{
			foreach (string Dir in P.GetPropertyValue("ExecutablePath").Split(';'))
			{
				if (string.IsNullOrWhiteSpace(Dir)) continue;
				string Candidate = Path.Combine(Dir.Trim(), Exe);
				if (File.Exists(Candidate))
					return Path.GetFullPath(Candidate);
			}
			throw new Exception("Cannot find " + Exe + " on ExecutablePath of " + P.FullPath);
		}

		// The C/C++ compiler the CL task would run: CLToolPath\CLToolExe when the toolset sets
		// them (ClangCl sets clang-cl.exe), else cl.exe on ExecutablePath.
		static string CompilerExecutable(Project P)
		{
			return ToolExecutable(P, "CL", "cl.exe");
		}

		// The executable a CPPTasks ToolTask would run: <Prefix>ToolPath\<Prefix>ToolExe when the
		// toolset sets them, else Default on ExecutablePath. ClangCl sets CLToolExe clang-cl.exe,
		// LinkToolExe lld-link.exe and LibToolExe llvm-lib.exe.
		static string ToolExecutable(Project P, string Prefix, string Default)
		{
			string ToolExe = P.GetPropertyValue(Prefix + "ToolExe");
			string ToolPath = P.GetPropertyValue(Prefix + "ToolPath");
			if (string.IsNullOrEmpty(ToolExe)) ToolExe = Default;
			string Found = !string.IsNullOrEmpty(ToolPath) && File.Exists(Path.Combine(ToolPath, ToolExe))
				? Path.GetFullPath(Path.Combine(ToolPath, ToolExe)) : FindTool(P, ToolExe);
			Track.Tools[Path.GetFileName(Found)] = Found;
			return Found;
		}

		// MSBuild is told to look for all four tools in fbtrack's directory, so the real ones have to be known
		// also when only MSBuild runs them.
		static void FindTools(Project P)
		{
			foreach (var Tool in new[] { new[] { "CL", "cl.exe" }, new[] { "Link", "link.exe" }, new[] { "Lib", "lib.exe" }, new[] { "RC", "rc.exe" } })
			{
				try
				{
					ToolExecutable(P, Tool[0], Tool[1]);
				}
				catch (Exception e)
				{
					Console.WriteLine(e.Message);
				}
			}
		}

		static string CompilerNode(string Exe, bool IsRc, Project P)
		{
			string Name;
			if (CompilerNodeNames.TryGetValue(Exe, out Name))
				return Name;
			Name = (IsRc ? "rc_" : "cc_") + CompilerNodeNames.Count;
			CompilerNodeNames[Exe] = Name;
			Track.Tools[Path.GetFileName(Exe)] = Exe;

			StringBuilder S = new StringBuilder(string.Format("Compiler('{0}')\n{{\n", Name));
			S.AppendFormat("\t.Executable = '{0}'\n", Esc(Exe));
			if (!IsRc)
				S.Append("\t.Environment =\n\t{\n" + EnvBody(P) + "\n\t}\n");
			S.Append(CompilerFiles(Exe, IsRc));
			S.Append("}\n\n");
			CompilerNodes[Name] = S.ToString();
			return Name;
		}

		// The family of a compiler, and the files a remote worker needs beside it.
		public static string CompilerFiles(string Exe, bool IsRc)
		{
			StringBuilder S = new StringBuilder();
			string FileName = Path.GetFileName(Exe).ToLowerInvariant();
			if (IsRc)
			{
				S.Append("\t.CompilerFamily = 'custom'\n");
			}
			else if (FileName == "clang-cl.exe")
			{
				S.Append("\t.CompilerFamily = 'clang-cl'\n");
			}
			else
			{
				S.Append("\t.CompilerFamily = 'msvc'\n");
				// The DLLs cl.exe loads from its own directory, plus the localized UI dll.
				// The directory also carries IDE and sanitizer DLLs the compiler never touches.
				string Dir = Path.GetDirectoryName(Exe);
				var Needed = new System.Text.RegularExpressions.Regex(@"^(c1|c1xx|c2|atlprov|tbbmalloc|vcruntime140.*|msvcp140.*|msobj140|mspdb140|mspdbcore|mspft140|mspdbst|cfgpersist|vcmeta|msvcdis140)\.dll$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
				var Extra = Directory.GetFiles(Dir, "*.dll").Where(f => Needed.IsMatch(Path.GetFileName(f))).ToList();
				if (File.Exists(Path.Combine(Dir, "mspdbsrv.exe")))
					Extra.Add(Path.Combine(Dir, "mspdbsrv.exe"));
				string Clui = Path.Combine(Dir, "1033", "clui.dll");
				if (!File.Exists(Clui))
				{
					var Loc = Directory.GetDirectories(Dir).Where(d => Path.GetFileName(d).All(char.IsDigit) && File.Exists(Path.Combine(d, "clui.dll"))).FirstOrDefault();
					Clui = Loc != null ? Path.Combine(Loc, "clui.dll") : null;
				}
				if (Clui != null)
					Extra.Add(Clui);
				S.Append("\t.ExtraFiles =\n\t{\n");
				S.Append(string.Join(",\n", Extra.Select(f => "\t\t'" + Esc(f) + "'")));
				S.Append("\n\t}\n");
			}
			return S.ToString();
		}

		static string SettingsBlock(Project P)
		{
			StringBuilder S = new StringBuilder();
			S.Append("Settings\n{\n\t.Environment =\n\t{\n");
			S.Append(EnvBody(P));
			S.Append("\n\t}\n}\n\n");
			return S.ToString();
		}

		// INCLUDE/LIB/PATH come from the toolset, so a sln mixing ClangCl and MSVC projects
		// needs them per compiler: clang's headers on cl.exe's INCLUDE break it (C1021).
		static string EnvBody(Project P)
		{
			var Env = new List<string>
			{
				"INCLUDE=" + P.GetPropertyValue("IncludePath"),
				"EXTERNAL_INCLUDE=" + P.GetPropertyValue("ExternalIncludePath"),
				"LIB=" + P.GetPropertyValue("LibraryPath"),
				"LIBPATH=" + P.GetPropertyValue("ReferencePath"),
				"PATH=" + P.GetPropertyValue("ExecutablePath") + ";" + Environment.GetEnvironmentVariable("SystemRoot") + "\\System32",
				"TMP=" + Path.GetTempPath(),
				"TEMP=" + Path.GetTempPath(),
				"SystemRoot=" + Environment.GetEnvironmentVariable("SystemRoot"),
			};
			return string.Join(",\n", Env.Select(e => "\t\t'" + Esc(e) + "'"));
		}

		// Splits an ObjectFileName value into the directory FASTBuild writes into and the
		// prefix it puts before the source's base name. "$(IntDir)" -> (IntDir, "");
		// "$(IntDir)dom_%(Filename).obj" -> (IntDir, "dom_").
		static void SplitObjectFileName(string ObjectFileName, string Source, string IntDir, out string Dir, out string Prefix)
		{
			Prefix = "";
			if (string.IsNullOrEmpty(ObjectFileName))
			{
				Dir = IntDir;
				return;
			}
			if (ObjectFileName.EndsWith("\\") || ObjectFileName.EndsWith("/"))
			{
				Dir = ObjectFileName;
				return;
			}
			Dir = Path.GetDirectoryName(ObjectFileName) + "\\";
			string File_ = Path.GetFileNameWithoutExtension(ObjectFileName);
			string Base = Path.GetFileNameWithoutExtension(Source);
			if (File_.EndsWith(Base, StringComparison.OrdinalIgnoreCase))
				Prefix = File_.Substring(0, File_.Length - Base.Length);
			else
				throw new Exception("Unsupported ObjectFileName " + ObjectFileName + " for " + Source);
		}

		static string ProjectDirRooted(Project P, string PathValue)
		{
			if (Path.IsPathRooted(PathValue))
				return Path.GetFullPath(PathValue);
			return Path.GetFullPath(Path.Combine(P.DirectoryPath, PathValue));
		}

		static private string GenerateBffFromVcxproj(string Config, string Platform, bool OneBff)
		{
			Project ActiveProject = CurrentProject.Proj;
			string N = CurrentProject.NodePrefix;
			PreBuildBatchFile = "";
			PostBuildBatchFile = "";

			string configType = ActiveProject.GetPropertyValue("ConfigurationType");
			switch(configType)
			{
				case "DynamicLibrary": BuildOutput = BuildType.DynamicLib; break;
				case "StaticLibrary": BuildOutput = BuildType.StaticLib; break;
				default:
				case "Application": BuildOutput = BuildType.Application; break;
			}

			string IntDir = ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("IntDir"));
			if (!IntDir.EndsWith("\\")) IntDir += "\\";
			NeedDirOf(IntDir);
			NeedDirOf(ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("OutDir")) + "\\");

			VcvarsAll = Path.Combine(ActiveProject.GetPropertyValue("VCInstallDir"), "Auxiliary", "Build", "vcvarsall.bat");
			VcvarsArch = (Platform == "Win32" || Platform == "x86") ? "x86" : (Platform == "ARM64" ? "arm64" : "x64");

			StringBuilder OutputString = new StringBuilder();
			if (!OneBff)
				OutputString.Append(SettingsBlock(ActiveProject));

			string CC = CompilerNode(CompilerExecutable(ActiveProject), false, ActiveProject);

			if (ActiveProject.GetItems("PreBuildEvent").Any())
			{
				var buildEvent = ActiveProject.GetItems("PreBuildEvent").First();
				string Command = buildEvent.GetMetadataValue("Command");
				if(!string.IsNullOrEmpty(Command))
				{
					string BatchText = "call \"" + VcvarsAll + "\" " + VcvarsArch + "\n";
					PreBuildBatchFile = Path.Combine(ActiveProject.DirectoryPath, Path.GetFileNameWithoutExtension(ActiveProject.FullPath) + "_prebuild.bat");
					File.WriteAllText(PreBuildBatchFile, BatchText + Command);
					OutputString.AppendFormat("Exec('{0}prebuild') \n{{\n", N);
					OutputString.AppendFormat("\t.ExecExecutable = '{0}' \n", Esc(PreBuildBatchFile));
					OutputString.AppendFormat("\t.ExecInput = '{0}' \n", Esc(PreBuildBatchFile));
					OutputString.AppendFormat("\t.ExecOutput = '{0}' \n", Esc(PreBuildBatchFile + ".txt"));
					OutputString.Append("\t.ExecUseStdOutAsOutput = true \n");
					OutputString.Append("}\n\n");
				}
			}

			string CompilerOptions = "";

			List<ObjectListNode> ObjectLists = new List<ObjectListNode>();
			var CompileItems = ActiveProject.GetItems("ClCompile");
			string PrecompiledHeaderString = "";

			// CL task properties that are build-system plumbing rather than compiler flags, or
			// that FASTBuild owns (/MP, the object file name).
			string[] ClSkip = new string[] { "ObjectFileName", "AssemblerListingLocation", "MultiProcessorCompilation", "ProcessorNumber",
				"TrackerLogDirectory", "MinimalRebuildFromTracking", "BuildingInIDE", "AcceptableNonZeroExitCodes" };

			foreach (var Item in CompileItems)
			{
				if (Item.GetMetadataValue("ExcludedFromBuild") == "true")
					continue;
				if (Item.GetMetadataValue("PrecompiledHeader") == "Create")
				{
					ToolTask CLtask = (ToolTask)Activator.CreateInstance(CPPTasksAssembly.GetType("Microsoft.Build.CPPTasks.CL"));
					CLtask.GetType().GetProperty("Sources").SetValue(CLtask, new TaskItem[] { new TaskItem() });
					string pchCompilerOptions = GenerateTaskCommandLine(CLtask, ClSkip.Concat(new string[] { "PrecompiledHeaderOutputFile" }).ToArray(), Item.Metadata) + " /FS";
					string PchDir, PchPrefix, PchSource = ProjectDirRooted(ActiveProject, Item.EvaluatedInclude), PchFile = ProjectDirRooted(ActiveProject, Item.GetMetadataValue("PrecompiledHeaderOutputFile"));
					SplitObjectFileName(Item.GetMetadataValue("ObjectFileName"), Item.EvaluatedInclude, IntDir, out PchDir, out PchPrefix);
					string PchObject = ProjectDirRooted(ActiveProject, PchDir) + PchPrefix + Path.GetFileNameWithoutExtension(PchSource) + ".obj";
					Track.PchObjects[PchFile] = PchObject;
					Track.TLogDirs[PchFile] = ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("TLogLocation"));
					PrecompiledHeaderString = "\t.PCHOptions = '" + Esc(string.Format("\"%1\" /Fp\"%2\" /Fo\"{1}\" {0} ", pchCompilerOptions, PchObject)) + "'\n";
					PrecompiledHeaderString += "\t.PCHInputFile = '" + Esc(PchSource) + "'\n";
					PrecompiledHeaderString += "\t.PCHOutputFile = '" + Esc(PchFile) + "'\n";
					break; //Assumes only one pch...
				}
			}

			foreach (var Item in CompileItems)
			{
				if (Item.GetMetadataValue("ExcludedFromBuild") == "true")
					continue;
				if (Item.GetMetadataValue("PrecompiledHeader") == "Create")
					continue;
				bool ExcludePrecompiledHeader = Item.GetMetadataValue("PrecompiledHeader") == "NotUsing";

				ToolTask Task = (ToolTask) Activator.CreateInstance(CPPTasksAssembly.GetType("Microsoft.Build.CPPTasks.CL"));
				Task.GetType().GetProperty("Sources").SetValue(Task, new TaskItem[] { new TaskItem() }); //CPPTasks throws an exception otherwise...
				string TempCompilerOptions = GenerateTaskCommandLine(Task, ClSkip, Item.Metadata) + " /FS";
				string CompileAs = Item.GetMetadataValue("CompileAs");
				if (CompileAs != "CompileAsC" && CompileAs != "CompileAsCpp")
				{
					if (Path.GetExtension(Item.EvaluatedInclude).ToLowerInvariant() == ".c")
						TempCompilerOptions += " /TC";
					else
						TempCompilerOptions += " /TP";
				}
				CompilerOptions = TempCompilerOptions;
				string OutDirForItem, Prefix;
				SplitObjectFileName(Item.GetMetadataValue("ObjectFileName"), Item.EvaluatedInclude, IntDir, out OutDirForItem, out Prefix);
				OutDirForItem = ProjectDirRooted(ActiveProject, OutDirForItem);
				string Input = ProjectDirRooted(ActiveProject, Item.EvaluatedInclude);
				string FormattedCompilerOptions = string.Format("\"%1\" /Fo\"%2\" {0}", TempCompilerOptions);
				Track.TLogDirs[OutDirForItem + Prefix + Path.GetFileNameWithoutExtension(Input) + ".obj"] = ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("TLogLocation"));
				string Pch = ExcludePrecompiledHeader ? "" : PrecompiledHeaderString;
				if(!ObjectLists.Any(el => el.AddIfMatches(Input, CC, OutDirForItem, Prefix, FormattedCompilerOptions, Pch)))
				{
					ObjectLists.Add(new ObjectListNode(Input, CC, OutDirForItem, Prefix, FormattedCompilerOptions, Pch));
				}
			}

			PrecompiledHeaderString = "";

			var ResourceCompileItems = ActiveProject.GetItems("ResourceCompile").Where(i => i.GetMetadataValue("ExcludedFromBuild") != "true").ToList();
			if (ResourceCompileItems.Any())
			{
				string RC = CompilerNode(FindTool(ActiveProject, "rc.exe"), true, ActiveProject);
				foreach (var Item in ResourceCompileItems)
				{
					ToolTask Task = (ToolTask)Activator.CreateInstance(CPPTasksAssembly.GetType("Microsoft.Build.CPPTasks.RC"));
					string ResourceCompilerOptions = GenerateTaskCommandLine(Task, new string[] { "ResourceOutputFileName", "DesigntimePreprocessorDefinitions", "TrackerLogDirectory", "MinimalRebuildFromTracking" }, Item.Metadata);

					string formattedCompilerOptions = string.Format("{0} /fo\"%2\" \"%1\"", ResourceCompilerOptions);
					string Input = ProjectDirRooted(ActiveProject, Item.EvaluatedInclude);
					if (!ObjectLists.Any(el => el.AddIfMatches(Input, RC, IntDir, "", formattedCompilerOptions, PrecompiledHeaderString)))
					{
						ObjectLists.Add(new ObjectListNode(Input, RC, IntDir, "", formattedCompilerOptions, PrecompiledHeaderString, ".res"));
					}
				}
			}

			int ActionNumber = 0;
			foreach (ObjectListNode ObjList in ObjectLists)
			{
				OutputString.Append(ObjList.ToString(N + "action_" + ActionNumber));
				ActionNumber++;
			}

			HasCompileActions = ActionNumber > 0;
			if (!HasCompileActions)
				Console.WriteLine(Path.GetFileName(ActiveProject.FullPath) + " has no actions to compile.");

			List<string> CompileActions = Enumerable.Range(0, ActionNumber).Select(x => string.Format("'{0}action_{1}'", N, x)).ToList();
			CurrentProject.OutputNode = "";
			CurrentProject.LinkNode = "";

			if (CurrentProject.Part == Part.Objects)
			{
				if (HasCompileActions)
				{
					CurrentProject.OutputNode = N + "objects";
					OutputString.AppendFormat("Alias('{0}')\n{{\n\t.Targets = {{ {1} }}\n}}\n\n", CurrentProject.OutputNode, string.Join(",", CompileActions));
				}
				return OutputString.ToString();
			}

			if (BuildOutput == BuildType.Application || BuildOutput == BuildType.DynamicLib)
			{
				CurrentProject.LinkNode = CurrentProject.OutputNode = N + "output";
				OutputString.AppendFormat("{0}('{1}')\n{{\n", BuildOutput == BuildType.Application ? "Executable" : "DLL", CurrentProject.OutputNode);
				OutputString.AppendFormat("\t.Linker = '{0}'\n", Esc(ToolExecutable(ActiveProject, "Link", "link.exe")));

				var LinkDefinitions = ActiveProject.ItemDefinitions["Link"];
				string OutputFile = ProjectDirRooted(ActiveProject, LinkDefinitions.GetMetadataValue("OutputFile"));
				NeedDirOf(OutputFile);
				Track.TLogDirs[OutputFile] = ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("TLogLocation"));

				if(HasCompileActions && !OneBff)
				{
					string DependencyOutputPath = Fwd(ProjectDirRooted(ActiveProject, LinkDefinitions.GetMetadataValue("ImportLibrary")));
					foreach (var deps in CurrentProject.Dependents)
					{
						deps.AdditionalLinkInputs += " \"" + DependencyOutputPath + "\" ";
					}
				}

				ToolTask Task = (ToolTask)Activator.CreateInstance(CPPTasksAssembly.GetType("Microsoft.Build.CPPTasks.Link"));
				bool Embedded = SetManifest(Task, ActiveProject);
				string LinkerOptions = GenerateTaskCommandLine(Task, new string[] { "OutputFile", "ProfileGuidedDatabase", "TrackerLogDirectory", "MinimalRebuildFromTracking", "BuildingInIDE", "ManifestInput", Embedded ? "ManifestFile" : "" }, LinkDefinitions.Metadata);

				if (!string.IsNullOrEmpty(CurrentProject.AdditionalLinkInputs))
				{
					LinkerOptions += CurrentProject.AdditionalLinkInputs;
				}
				foreach (string Library in Scope.LibraryItems(ActiveProject).Where(l => !OneBff || !IsNodeName(l)))
					LinkerOptions += " \"" + Fwd(ProjectDirRooted(ActiveProject, Library)) + "\"";
				OutputString.AppendFormat("\t.LinkerOptions = '{0}'\n", Esc("\"%1\" /OUT:\"%2\" " + LinkerOptions));
				OutputString.AppendFormat("\t.LinkerOutput = '{0}'\n", Esc(OutputFile));

				var Libraries = new List<string>(CompileActions);
				if (OneBff)
				{
					// For a DLL node FASTBuild passes its import library.
					Libraries.AddRange(Scope.LinkedProjects(CurrentProject).Concat(CurrentProject.NamedLibraries.Values)
						.Where(p => p.LinkNode.Length > 0).Distinct().Select(p => "'" + p.LinkNode + "'"));
				}
				OutputString.Append("\t.Libraries = { ");
				OutputString.Append(string.Join(",", Libraries));
				OutputString.Append(" }\n");

				OutputString.Append("}\n\n");
			}
			else if(BuildOutput == BuildType.StaticLib && HasCompileActions)
			{
				CurrentProject.LinkNode = CurrentProject.OutputNode = N + "output";
				OutputString.AppendFormat("Library('{0}')\n{{\n", CurrentProject.OutputNode);
				OutputString.AppendFormat("\t.Compiler = '{0}'\n", CC);
				OutputString.AppendFormat("\t.CompilerOptions = '{0}'\n", Esc(string.Format("\"%1\" /Fo\"%2\" /c {0}", CompilerOptions)));
				OutputString.AppendFormat("\t.CompilerOutputPath = '{0}'\n", Esc(IntDir));
				OutputString.AppendFormat("\t.Librarian = '{0}'\n", Esc(ToolExecutable(ActiveProject, "Lib", "lib.exe")));

				var LibDefinitions = ActiveProject.ItemDefinitions["Lib"];
				string OutputFile = ProjectDirRooted(ActiveProject, LibDefinitions.GetMetadataValue("OutputFile"));
				NeedDirOf(OutputFile);
				Track.TLogDirs[OutputFile] = ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("TLogLocation"));

				if(!OneBff)
				{
					foreach (var deps in CurrentProject.Dependents)
					{
						deps.AdditionalLinkInputs += " \"" + Fwd(OutputFile) + "\" ";
					}
				}

				ToolTask task = (ToolTask)Activator.CreateInstance(CPPTasksAssembly.GetType("Microsoft.Build.CPPTasks.LIB"));
				string linkerOptions = GenerateTaskCommandLine(task, new string[] { "OutputFile", "TrackerLogDirectory", "MinimalRebuildFromTracking" }, LibDefinitions.Metadata);
				if(!OneBff && !string.IsNullOrEmpty(CurrentProject.AdditionalLinkInputs))
				{
					linkerOptions += CurrentProject.AdditionalLinkInputs;
				}
				OutputString.AppendFormat("\t.LibrarianOptions = '{0}'\n", Esc("\"%1\" /OUT:\"%2\" " + linkerOptions));
				OutputString.AppendFormat("\t.LibrarianOutput = '{0}'\n", Esc(OutputFile));

				OutputString.Append("\t.LibrarianAdditionalInputs = { ");
				OutputString.Append(string.Join(",", CompileActions));
				OutputString.Append(" }\n");

				OutputString.Append("}\n\n");
			}

			if (ActiveProject.GetItems("PostBuildEvent").Any() && !string.IsNullOrEmpty(CurrentProject.OutputNode))
			{
				ProjectItem BuildEvent = ActiveProject.GetItems("PostBuildEvent").First();
				string Command = BuildEvent.GetMetadataValue("Command");
				if(!string.IsNullOrEmpty(Command))
				{
					string BatchText = "call \"" + VcvarsAll + "\" " + VcvarsArch + "\n";
					PostBuildBatchFile = Path.Combine(ActiveProject.DirectoryPath, Path.GetFileNameWithoutExtension(ActiveProject.FullPath) + "_postbuild.bat");
					File.WriteAllText(PostBuildBatchFile, BatchText + Command);
					OutputString.AppendFormat("Exec('{0}postbuild') \n{{\n", N);
					OutputString.AppendFormat("\t.ExecExecutable = '{0}' \n", Esc(PostBuildBatchFile));
					OutputString.AppendFormat("\t.ExecInput = '{0}' \n", Esc(PostBuildBatchFile));
					OutputString.AppendFormat("\t.ExecOutput = '{0}' \n", Esc(PostBuildBatchFile + ".txt"));
					OutputString.AppendFormat("\t.PreBuildDependencies = '{0}' \n", CurrentProject.OutputNode);
					OutputString.Append("\t.ExecUseStdOutAsOutput = true \n");
					OutputString.Append("}\n\n");
					CurrentProject.OutputNode = N + "postbuild";
				}
			}

			// NuGet native packages hand MSBuild their runtime files as ReferenceCopyLocalPaths,
			// which _CopyFilesMarkedCopyLocal copies into OutDir; the item and include/lib
			// settings arrive already evaluated, so only the copy needs a node.
			if (BuildOutput == BuildType.Application || BuildOutput == BuildType.DynamicLib)
			{
				var CopyLocal = ActiveProject.GetItems("ReferenceCopyLocalPaths")
					.Select(i => ProjectDirRooted(ActiveProject, i.EvaluatedInclude))
					.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				if (CopyLocal.Any() && !string.IsNullOrEmpty(CurrentProject.OutputNode))
				{
					string OutDir = ProjectDirRooted(ActiveProject, ActiveProject.GetPropertyValue("OutDir"));
					if (!OutDir.EndsWith("\\")) OutDir += "\\";
					// Projects sharing an OutDir copy the same files; FASTBuild allows one node per
					// target, so later projects depend on the node that already owns it.
					var Targets = new List<string> { CurrentProject.OutputNode };
					var Fresh = new List<string>();
					foreach (string Src in CopyLocal)
					{
						string Dst = OutDir + Path.GetFileName(Src);
						string Owner;
						if (CopiedTo.TryGetValue(Dst, out Owner))
						{
							if (!Targets.Contains(Owner)) Targets.Add(Owner);
						}
						else
						{
							CopiedTo[Dst] = N + "copylocal";
							Fresh.Add(Src);
						}
					}
					if (Fresh.Any())
					{
						OutputString.AppendFormat("Copy('{0}copylocal')\n{{\n", N);
						OutputString.Append("\t.Source = { " + string.Join(",", Fresh.Select(c => "'" + Esc(c) + "'")) + " }\n");
						OutputString.AppendFormat("\t.Dest = '{0}'\n", Esc(OutDir));
						OutputString.Append("}\n\n");
						Targets.Add(N + "copylocal");
					}
					OutputString.AppendFormat("Alias('{0}final')\n{{\n\t.Targets = {{ {1} }}\n}}\n\n", N, string.Join(", ", Targets.Select(t => "'" + t + "'")));
					CurrentProject.OutputNode = N + "final";
				}
			}

			if (!OneBff)
			{
				OutputString.Insert(0, MkdirsNode(BFFOutputFilePath));
				foreach (var c in CompilerNodes)
					OutputString.Insert(0, c.Value);
				CompilerNodes.Clear();
				CompilerNodeNames.Clear();
				OutputString.AppendFormat("Alias ('all')\n{{\n\t.Targets = {{ '{0}' }}\n}} ", string.IsNullOrEmpty(CurrentProject.OutputNode) ? "" : CurrentProject.OutputNode);
				File.WriteAllText(BFFOutputFilePath, OutputString.ToString());
			}
			return OutputString.ToString();
		}

		// Output directories the tools expect to exist: MSBuild's MakeDirsForCl/Link create
		// them before compiling; here an Exec node does.
		static Dictionary<string, string> CopiedTo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		static SortedSet<string> NeededDirs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
		static readonly HashSet<string> FileOutputProperties = new HashSet<string>
		{
			"ProgramDataBaseFileName", "PrecompiledHeaderOutputFile", "ProgramDatabaseFile", "ImportLibrary", "MapFileName",
			"XMLDocumentationFileName", "BrowseInformationFile", "OutputFile"
		};

		static void NeedDirOf(string PathValue)
		{
			if (string.IsNullOrEmpty(PathValue) || PathValue.IndexOfAny(new[] { '%', '$', '"' }) >= 0 || !Path.IsPathRooted(PathValue))
				return;
			NeededDirs.Add(PathValue.EndsWith("\\") || PathValue.EndsWith("/") ? PathValue.TrimEnd('\\', '/') : Path.GetDirectoryName(PathValue));
		}

		static string MkdirsNode(string BffPath)
		{
			string Bat = BffPath + ".mkdirs.bat";
			File.WriteAllText(Bat, "@echo off\r\n" + string.Join("", NeededDirs.Select(d => "if not exist \"" + d + "\" mkdir \"" + d + "\"\r\n")) + "echo done\r\n");
			NeededDirs.Clear();
			StringBuilder S = new StringBuilder("Exec('mkdirs')\n{\n");
			S.AppendFormat("\t.ExecExecutable = '{0}\\System32\\cmd.exe'\n", Esc(Environment.GetEnvironmentVariable("SystemRoot")));
			S.AppendFormat("\t.ExecArguments = '/c \"{0}\"'\n", Esc(Bat));
			S.AppendFormat("\t.ExecOutput = '{0}'\n", Esc(Bat + ".txt"));
			S.Append("\t.ExecUseStdOutAsOutput = true\n");
			S.Append("\t.ExecAlways = true\n");
			S.Append("}\n\n");
			return S.ToString();
		}

		// Whether a name in the linker options stands for a library this .bff builds. It then goes into .Libraries,
		// so that FASTBuild links after building it.
		static bool IsNodeName(string Name)
		{
			MSFBProject P;
			return CurrentProject.NamedLibraries.TryGetValue(Name, out P) && P.LinkNode.Length > 0;
		}

		// Task properties holding paths. MSBuild runs the tools from the project directory;
		// FASTBuild runs them from the bff's, so relative values are rooted at the project.
		static readonly HashSet<string> PathProperties = new HashSet<string>
		{
			"AdditionalIncludeDirectories", "AdditionalUsingDirectories", "ForcedIncludeFiles", "ProgramDataBaseFileName",
			"PrecompiledHeaderOutputFile", "BrowseInformationFile", "XMLDocumentationFileName", "ModuleOutputFile",
			"ModuleDependenciesFile", "SourceDependenciesFile", "AdditionalBMIDirectories", "AdditionalModuleDependencies",
			"AdditionalHeaderUnitDependencies", "ProgramDatabaseFile", "ImportLibrary", "MapFileName", "ManifestFile",
			"AdditionalLibraryDirectories", "ModuleDefinitionFile", "StripPrivateSymbols", "AdditionalManifestDependencies",
			"LinkTimeCodeGenerationObjectFile", "AdditionalDependencies"
		};

		static string RootPathList(string ProjectDir, string Value, bool OnlyExisting)
		{
			var Parts = Value.Split(';').Select(e =>
			{
				string T = e.Trim();
				if (T.Length == 0 || Path.IsPathRooted(T) || T.IndexOfAny(new[] { '%', '$', '"' }) >= 0)
					return T;
				string Rooted = Path.GetFullPath(Path.Combine(ProjectDir, T));
				if (OnlyExisting && !File.Exists(Rooted))
					return T; // A bare library name such as ws2_32.lib, found on LIB.
				if ((T.EndsWith("\\") || T.EndsWith("/")) && !Rooted.EndsWith("\\"))
					Rooted += "\\";
				return Rooted;
			});
			return string.Join(";", Parts);
		}

		// What the Link target sets from properties and from the Manifest items, not from the Link items: without
		// it the program has no manifest, so no UTF-8 code page, DPI awareness or UAC level either.
		// True when the manifest goes into the program, which leaves no separate manifest file.
		static bool SetManifest(ToolTask Task, Project P)
		{
			Action<string, object> Set = (Name, Value) =>
			{
				PropertyInfo Prop = Task.GetType().GetProperty(Name);
				if (Prop != null) Prop.SetValue(Task, Value);
			};
			Func<string, bool> IsTrue = v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
			string Incremental = P.GetPropertyValue("LinkIncremental");
			if (!string.IsNullOrEmpty(Incremental))
				Set("LinkIncremental", IsTrue(Incremental));
			if (!IsTrue(P.GetPropertyValue("GenerateManifest")))
			{
				Set("GenerateManifest", false);
				return false;
			}
			Set("GenerateManifest", true);
			if (!IsTrue(P.GetPropertyValue("EmbedManifest")))
				return false;
			Set("ManifestEmbed", true);

			var Files = new List<string>();
			Files.AddRange(P.ItemDefinitions["Link"].GetMetadataValue("ManifestInput").Split(';'));
			Files.AddRange(P.GetItems("Manifest").Where(i => !IsTrue(i.GetMetadataValue("ExcludedFromBuild"))).Select(i => i.EvaluatedInclude));
			ProjectItemDefinition Manifest;
			if (P.ItemDefinitions.TryGetValue("Manifest", out Manifest))
			{
				Files.AddRange(Manifest.GetMetadataValue("AdditionalManifestFiles").Split(';'));
				string Dir = P.GetPropertyValue("VCManifestDir");
				if (string.IsNullOrEmpty(Dir))
					Dir = P.GetPropertyValue("VCToolsInstallDir") + @"include\Manifest\";
				string Dpi = Manifest.GetMetadataValue("EnableDPIAwareness");
				if (IsTrue(Dpi)) Files.Add(Dir + "dpiaware.manifest");
				else if (Dpi == "PerMonitorHighDPIAware") Files.Add(Dir + "PerMonitorHighDPIAware.manifest");
				if (IsTrue(Manifest.GetMetadataValue("EnableSegmentHeap")) && File.Exists(Dir + "segmentheap.manifest"))
					Files.Add(Dir + "segmentheap.manifest");
			}
			string[] Inputs = Files.Select(f => f.Trim()).Where(f => f.Length > 0).Select(f => ProjectDirRooted(P, f)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
			if (Inputs.Length > 0)
				Set("ManifestInput", Inputs);
			return true;
		}

		public static string GenerateTaskCommandLine(
			ToolTask Task,
			string[] PropertiesToSkip,
			IEnumerable<ProjectMetadata> MetaDataList)
		{
			string ProjectDir = CurrentProject.Proj.DirectoryPath;
			// Visual Studio compiles with /Zi after this, and that can't use a precompiled header made with /Z7.
			bool Z7 = CommandLineOptions.Z7 && !MetaDataList.Any(m => m.Name == "PrecompiledHeader" && (m.EvaluatedValue == "Create" || m.EvaluatedValue == "Use"));
			foreach (ProjectMetadata MetaData in MetaDataList)
			{
				if (PropertiesToSkip.Contains(MetaData.Name))
					continue;

				var MatchingProps = Task.GetType().GetProperties().Where(prop => prop.Name == MetaData.Name);
				if (MatchingProps.Any() && !string.IsNullOrEmpty(MetaData.EvaluatedValue))
				{
					string EvaluatedValue = MetaData.EvaluatedValue.Trim();
					if (Z7 && MetaData.Name == "DebugInformationFormat" &&
						(EvaluatedValue == "ProgramDatabase" || EvaluatedValue == "EditAndContinue"))
						EvaluatedValue = "OldStyle";
					if (MetaData.Name == "AdditionalDependencies" && !string.IsNullOrEmpty(CommandLineOptions.OneBff))
						EvaluatedValue = string.Join(";", EvaluatedValue.Split(';').Where(n => !IsNodeName(n.Trim())));
					if (PathProperties.Contains(MetaData.Name))
						EvaluatedValue = RootPathList(ProjectDir, EvaluatedValue, MetaData.Name == "AdditionalDependencies");
					if (Z7 && MetaData.Name == "ProgramDataBaseFileName" && EvaluatedValue.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
						Track.Pdbs[ProjectDirRooted(CurrentProject.Proj, EvaluatedValue)] = CompilerExecutable(CurrentProject.Proj);
					if (FileOutputProperties.Contains(MetaData.Name) && EvaluatedValue.IndexOfAny(new[] { '%', '$', '"', ';' }) < 0)
						NeedDirOf(ProjectDirRooted(CurrentProject.Proj, EvaluatedValue));
					if(MetaData.Name == "AdditionalIncludeDirectories")
					{
						EvaluatedValue = EvaluatedValue.Replace("\\\\", "\\");
						EvaluatedValue = EvaluatedValue.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
					}

					PropertyInfo propInfo = MatchingProps.First(); //Dubious
					if (!propInfo.CanWrite)
						continue;
					if (propInfo.PropertyType.IsArray && propInfo.PropertyType.GetElementType() == typeof(string))
					{
						propInfo.SetValue(Task, EvaluatedValue.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries));
					}
					else if (propInfo.PropertyType.IsArray)
					{
						continue; // ITaskItem[] and friends are inputs, not flags.
					}
					else
					{
						propInfo.SetValue(Task, Convert.ChangeType(EvaluatedValue, propInfo.PropertyType));
					}
				}
			}

			var GenCmdLineMethod = Task.GetType().GetRuntimeMethods().Where(meth => meth.Name == "GenerateCommandLine").First(); //Dubious
			var Params = GenCmdLineMethod.GetParameters();
			string CommandLine = GenCmdLineMethod.Invoke(Task, Params.Select(p => Type.Missing).ToArray()) as string;
			// A directory ends in \\" on the tool's command line. FASTBuild reads that as an escaped quote and loses
			// track of the arguments after it, so a worker still gets /FI and /Fd, which name files of this machine.
			return CommandLine?.Replace("\\\\\"", "/\"");
		}
	}

}
