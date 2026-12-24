// MSBuild.cs - runs MSBuild over the solution, with its own tools or with fbtrack.exe in place of them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

using Microsoft.Build.Evaluation;

namespace msfastbuild
{
	public class MSBuild
	{
		public readonly string Exe, Target, Config, Platform;
		public string OnlyProject = null; // The MSBuild target of one project of the solution.
		public List<string[]> EventsRan = new List<string[]>(); // Project, configuration and platform of the pre-link events that ran already.
		public bool EventsDone; // Whether the pre-build events ran already.

		public MSBuild(string Exe, string Target, string Config, string Platform)
		{
			this.Exe = Exe;
			this.Target = Target;
			this.Config = Config;
			this.Platform = Platform;
		}

		// Asks how the tools would be called. Nothing is compiled.
		public bool Record(string Calls, string Targets)
		{
			return Run(" /m " + Tools() + msfastbuild.Record.Properties + Import(Targets), "MSFB_CALLS", Calls);
		}

		// Many targets run again when a file the project imports is newer than what they made, and this one is not a part of the project.
		public static void WriteTargets(string FileName, string Text)
		{
			File.WriteAllText(FileName, Text);
			File.SetLastWriteTimeUtc(FileName, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		}

		static string Import(string Targets)
		{
			return " \"/p:ForceImportAfterCppTargets=" + Escape(Targets) + "\"";
		}

		// The last pass. With a manifest, fbtrack passes on what is built already and runs the real tools for the rest.
		public bool Build(string Manifest = null)
		{
			string Only = OnlyProject == null ? "" : " \"/t:" + OnlyProject + "\"";
			if (Manifest == null)
				return Run(Only + " /m" + (EventsDone ? " /p:PreBuildEventUseInBuild=false" : ""), null, null);
			Track.MakePdbs();
			// Or MSBuild deletes the object of every call with a single source first. Visual Studio 2022 doesn't listen to the property.
			string Targets = Manifest + ".targets";
			// Those pre-link events ran a moment ago, and some can't run twice.
			string Ran = string.Concat(EventsRan.Select(e => "    <PreLinkEventUseInBuild Condition=\"'$(MSBuildProjectFullPath)|$(Configuration)|$(Platform)' == '" + Text(string.Join("|", e)) + "'\">false</PreLinkEventUseInBuild>\n"));
			WriteTargets(Targets, "<Project>\n  <PropertyGroup>\n" + Ran + "  </PropertyGroup>\n  <Target Name=\"MsfastbuildKeep\" BeforeTargets=\"ClCompile\" Condition=\"'@(ClCompile)' != ''\">\n    <ItemGroup>\n      <ClCompile><DeleteOutputBeforeExecute>false</DeleteOutputBeforeExecute></ClCompile>\n    </ItemGroup>\n  </Target>\n</Project>\n");
			return Run(Only + " /m" + (EventsDone ? " /p:PreBuildEventUseInBuild=false" : "") + Tools() + Import(Targets), "MSFB_MANIFEST", Manifest);
		}

		// As it has to be in a project file.
		static string Text(string S)
		{
			return System.Security.SecurityElement.Escape(string.Concat(S.Select(c => "%;$@'()*?=".IndexOf(c) < 0 ? c.ToString() : "%" + ((int)c).ToString("X2"))));
		}

		// Runs only the pre-build events.
		public bool RunEvents(List<string[]> Events, string FileName)
		{
			string Solution = Target.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ? "" : string.Concat(new[]
			{
				"SolutionDir=" + Text(Path.GetDirectoryName(Target) + "\\"), "SolutionPath=" + Text(Target), "SolutionFileName=" + Text(Path.GetFileName(Target)),
				"SolutionName=" + Text(Path.GetFileNameWithoutExtension(Target)), "SolutionExt=" + Text(Path.GetExtension(Target))
			}.Select(p => ";" + p));
			File.WriteAllText(FileName, "<Project DefaultTargets=\"Build\">\n  <ItemGroup>\n" + string.Concat(Events.Select(e =>
				"    <P Include=\"" + Text(e[0]) + "\" Properties=\"Configuration=" + Text(e[1]) + ";Platform=" + Text(e[2]) + Solution + "\" />\n"))
				+ "  </ItemGroup>\n  <Target Name=\"Build\">\n    <MSBuild Projects=\"@(P)\" Targets=\"PrepareForBuild;PreBuildEvent\" BuildInParallel=\"true\" />\n  </Target>\n</Project>\n");
			return Run(" /m", null, null, FileName);
		}

		bool Run(string Arguments, string Name, string Value, string Project = null)
		{
			if (Host.Cancelled)
				return false;
			var Info = new ProcessStartInfo(Exe, "\"" + (Project ?? Target) + "\"" + Arguments + " /nr:false /nologo /v:m \"/p:Configuration=" + Escape(Config) + "\" \"/p:Platform=" + Escape(Platform) + "\"");
			Info.UseShellExecute = false;
			if (Name != null)
				Info.EnvironmentVariables[Name] = Value;
			using (Process P = Process.Start(Info))
			{
				Host.Wait(P);
				return P.ExitCode == 0;
			}
		}

		// MSBuild reads %20 as a space and a semicolon as the end.
		static string Escape(string S)
		{
			return S.Replace("%", "%25").Replace(";", "%3B");
		}

		static readonly string[] Names = { "cl.exe", "link.exe", "lib.exe", "rc.exe", "clang-cl.exe", "lld-link.exe", "llvm-lib.exe", "llvm-rc.exe" };

		// Copies of fbtrack.exe under the names of the tools, and the properties that point MSBuild there.
		public static string StandIns()
		{
			string Stub = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fbtrack.exe");
			// Not beside this program, which may be where nobody can write. A running copy can't be replaced, so each version has its own.
			string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "msfastbuild", "fbtrack-" + File.GetLastWriteTimeUtc(Stub).Ticks);
			Directory.CreateDirectory(Dir);
			foreach (string Name in Names.Select(n => Path.Combine(Dir, n)).Where(n => !File.Exists(n)))
			{
				// Another msfastbuild may be doing the same, and nobody may find half a file.
				string New = Name + "." + Guid.NewGuid().ToString("N");
				File.Copy(Stub, New);
				try { File.Move(New, Name); }
				catch (IOException) { File.Delete(New); }
			}
			return Dir;
		}

		static string Tools()
		{
			string Dir = StandIns();
			return string.Concat(new[] { "CL", "Link", "Lib", "RC" }.Select(t => " \"/p:" + t + "ToolPath=" + Escape(Dir) + "\""))
				+ " /p:CLDeleteOutputOnExecute=false";
		}

		// Every file a project is made of.
		public IEnumerable<string> ImportsOf(string Project, string Config, string Platform)
		{
			var Globals = new Dictionary<string, string> { { "Configuration", Config }, { "Platform", Platform } };
			if (!string.Equals(Project, Target, StringComparison.OrdinalIgnoreCase))
			{
				Globals["SolutionDir"] = Path.GetDirectoryName(Target) + "\\";
				Globals["SolutionPath"] = Target;
			}
			using (var Collection = new ProjectCollection(Globals))
			{
				// As in a build. Otherwise items that aren't used are looked at too, and with some names of folders that is an error.
				var P = new Project(Project, null, null, Collection, ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition);
				if (P.GetPropertyValue("ForceImportAfterCppTargets").Length > 0)
					throw new NotSupportedException(Path.GetFileName(Project) + " sets ForceImportAfterCppTargets, which msfastbuild needs for itself");
				foreach (string Tool in new[] { "CL", "Link", "Lib", "RC" })
				{
					// fbtrack takes the first tool on the path, and only knows these names.
					string Dir = P.GetPropertyValue(Tool + "ToolPath"), Name = P.GetPropertyValue(Tool + "ToolExe");
					if (Name.Length == 0) Name = Tool.ToLowerInvariant() + ".exe";
					string First = P.GetPropertyValue("ExecutablePath").Split(';').Where(d => d.Length > 0).Select(d => Path.Combine(d, Name)).FirstOrDefault(File.Exists);
					if (!Names.Contains(Name, StringComparer.OrdinalIgnoreCase) || Dir.Length > 0 && File.Exists(Path.Combine(Dir, Name))
						&& (First == null || !string.Equals(Path.GetFullPath(Path.Combine(Dir, Name)), Path.GetFullPath(First), StringComparison.OrdinalIgnoreCase)))
						throw new NotSupportedException(Path.GetFileName(Project) + " has a " + Name + " of its own at " + Dir);
				}
				return P.Imports.Select(i => i.ImportedProject.FullPath).Concat(new[] { Project }).ToList();
			}
		}
	}
}
