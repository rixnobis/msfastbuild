// Track.cs - after a FASTBuild, lets MSBuild write its own tracking files without compiling.
// The stand-in for the tools is fbtrack; this file writes its manifest and starts MSBuild.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace msfastbuild
{
	public static class Track
	{
		// Real tools by executable name, and the tracking directory of each output, filled during generation.
		public static readonly Dictionary<string, string> Tools = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public static readonly Dictionary<string, string> TLogDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		// FASTBuild's node for a precompiled header is the .pch; MSBuild knows it by the object made with it.
		public static readonly Dictionary<string, string> PchObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		// The .pdb files the projects ask for with /Zi, and a compiler to make them. Built with /Z7 (-z), nothing writes them, and
		// MSBuild misses them as outputs; it also deletes a .pch whose .pdb is gone.
		public static readonly Dictionary<string, string> Pdbs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		static void MakePdbs()
		{
			string Dir = Path.Combine(Path.GetTempPath(), "msfastbuild" + Process.GetCurrentProcess().Id);
			Directory.CreateDirectory(Dir);
			string Empty = Path.Combine(Dir, "empty.cpp");
			File.WriteAllText(Empty, "");
			System.Threading.Tasks.Parallel.ForEach(Pdbs.Where(p => !File.Exists(p.Key)), new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 }, P =>
			{
				Directory.CreateDirectory(Path.GetDirectoryName(P.Key));
				var Info = new ProcessStartInfo(P.Value, "/nologo /c /Zi \"/Fd" + P.Key + "\" \"/Fo" + Path.Combine(Dir, Guid.NewGuid() + ".obj") + "\" \"" + Empty + "\"");
				Info.UseShellExecute = false;
				Info.RedirectStandardOutput = true;
				using (Process C = Process.Start(Info))
				{
					C.StandardOutput.ReadToEnd();
					C.WaitForExit();
				}
			});
			Directory.Delete(Dir, true);
		}

		// Project directory and tracking directory, for every project, also those FASTBuild leaves to MSBuild.
		public static readonly HashSet<string> Projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public static bool Run(string FBuild, string BffPath, string MSBuild, string Target, string Config, string Platform)
		{
			if (Host.Cancelled)
				return false;
			string Manifest = BffPath + ".track.txt";
			int Count = WriteManifest(FBuild, BffPath, Manifest);
			if (Count < 0)
				return false;
			Console.WriteLine("Tracking " + Count + " objects through MSBuild");
			return RunMSBuild(Manifest, null, null, MSBuild, Target, Config, Platform);
		}

		// The MSBuild target of the one project to build, empty for the whole solution.
		public static string OnlyProject = "";

		// With a manifest, fbtrack stands in for the tools and passes on what FASTBuild made. With a directory for calls it only
		// writes down how the tools are called. With neither, this is a plain build.
		public static bool RunMSBuild(string Manifest, string Calls, string Targets, string MSBuild, string Target, string Config, string Platform)
		{
			if (Host.Cancelled)
				return false;
			string Arguments = "\"" + Target + "\"" + (Calls == null ? OnlyProject : "") + " /m /nr:false /nologo /v:m \"/p:Configuration=" + Config + "\" \"/p:Platform=" + Platform + "\"";
			if (Manifest != null)
				MakePdbs();
			if (Manifest != null || Calls != null)
			{
				string ToolDir = CopyStub();
				if (ToolDir == null)
					return false;
				Arguments += string.Concat(new[] { "CL", "Link", "Lib", "RC" }.Select(t => " \"/p:" + t + "ToolPath=" + ToolDir + "\""))
					+ " /p:CLDeleteOutputOnExecute=false"; // Or MSBuild deletes the object of every single-source call first.
			}
			if (Calls != null)
				Arguments += Record.Properties + " \"/p:ForceImportAfterCppTargets=" + Targets + "\"";
			var Info = new ProcessStartInfo(MSBuild, Arguments);
			Info.UseShellExecute = false;
			if (Manifest != null)
				Info.EnvironmentVariables["MSFB_MANIFEST"] = Manifest;
			if (Calls != null)
				Info.EnvironmentVariables["MSFB_CALLS"] = Calls;
			using (Process P = Process.Start(Info))
			{
				P.WaitForExit();
				return P.ExitCode == 0;
			}
		}

		static string CopyStub()
		{
			string Here = AppDomain.CurrentDomain.BaseDirectory;
			string Stub = Path.Combine(Here, "fbtrack.exe");
			if (!File.Exists(Stub))
			{
				Console.WriteLine("fbtrack.exe is missing beside msfastbuild.exe.");
				return null;
			}
			// Not beside this program, which may be where nobody can write. A running copy can't be replaced, so each version has its own.
			string ToolDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "msfastbuild", "fbtrack-" + File.GetLastWriteTimeUtc(Stub).Ticks);
			Directory.CreateDirectory(ToolDir);
			foreach (string Tool in Tools.Keys.Concat(new[] { "cl.exe", "link.exe", "lib.exe", "rc.exe", "clang-cl.exe", "lld-link.exe", "llvm-lib.exe", "llvm-rc.exe" }).Distinct(StringComparer.OrdinalIgnoreCase))
				if (!File.Exists(Path.Combine(ToolDir, Tool)))
					File.Copy(Stub, Path.Combine(ToolDir, Tool));
			return ToolDir;
		}

		// With -x the projects are not read here, and fbtrack finds the directory by itself.
		static bool FindDir(string Output, out string Dir)
		{
			return TLogDirs.TryGetValue(Output, out Dir) || (Dir = "") == "" && msfastbuild.CommandLineOptions.Exact;
		}

		// The manifest for a build that didn't go through FASTBuild.
		public static void WriteManifest(Plan P, Dictionary<string, List<string>> Includes, string Manifest)
		{
			var Ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var FileLines = new StringBuilder();
			var Lines = new StringBuilder();
			foreach (Step S in P.Steps)
			{
				if (!S.Compiles) { Lines.Append("O\t" + S.Output + "\t\n"); continue; }
				List<string> Files;
				if (!Includes.TryGetValue(S.Output, out Files)) continue; // Resources always go to the real rc.
				var Deps = new List<int>();
				foreach (string F in Files.Concat(S.AllInputs.Skip(1)))
				{
					int Id;
					if (!Ids.TryGetValue(F, out Id))
					{
						Ids[F] = Id = Ids.Count;
						FileLines.Append("F\t" + F + "\n");
					}
					Deps.Add(Id);
				}
				Lines.Append("C\t" + S.Output + "\t" + S.Inputs[0] + "\t\t" + string.Join(" ", Deps) + "\t" + (S.Kind == StepKind.Precompile ? S.Precompiled : "") + "\n");
			}
			File.WriteAllText(Manifest, FileLines.ToString() + Lines);
		}

		static void SplitLine(string Line, out int Indent, out string Kind, out string Name)
		{
			string Text = Line.TrimStart(' ');
			int Space = Text.IndexOf(' ');
			Indent = Line.Length - Text.Length;
			Kind = Space < 0 ? Text : Text.Substring(0, Space);
			Name = Space < 0 ? "" : DriveMap.FromDrive(Text.Substring(Space + 1));
		}

		// `FBuild -showdeps` prints the dependency database as a tree, two spaces per level:
		//   Object <path>
		//     Static            compiler, source
		//     Dynamic           every file the compiler reported as included
		static int WriteManifest(string FBuild, string BffPath, string Manifest)
		{
			var Info = new ProcessStartInfo(FBuild, "-config \"" + BffPath + "\" -showdeps all");
			Info.UseShellExecute = false;
			Info.RedirectStandardOutput = true;
			Info.StandardOutputEncoding = Encoding.UTF8;
			Info.WorkingDirectory = Path.GetDirectoryName(BffPath);

			var Ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var FileLines = new StringBuilder();
			var Lines = new StringBuilder();
			foreach (string Project in Projects)
				Lines.Append("P\t" + Project + "\n");
			foreach (var T in Tools)
				Lines.Append("T\t" + T.Key + "\t" + T.Value + "\n");

			int Count = 0;
			var Output = new List<string>();
			using (Process P = Process.Start(Info))
			{
				string Line;
				while ((Line = P.StandardOutput.ReadLine()) != null)
					Output.Add(Line);
				P.WaitForExit();
				if (P.ExitCode != 0)
				{
					Console.WriteLine("FBuild -showdeps failed with " + P.ExitCode + ".");
					return -1;
				}
			}

			// A node is listed in full where it comes up first, which for a .pch is inside its first user.
			for (int I = 0; I < Output.Count; I++)
			{
				int Level;
				string Kind, Name, Dir;
				SplitLine(Output[I], out Level, out Kind, out Name);
				if (Name.Length == 0) continue;
				if (Kind == "Exe" || Kind == "DLL" || Kind == "Library")
				{
					if (FindDir(Name, out Dir))
						Lines.Append("O\t" + Name + "\t" + Dir + "\n");
					continue;
				}
				if (Kind != "Object" || !FindDir(Name, out Dir)) continue;

				string Source = null, Section = "";
				bool Usable = true;
				var Deps = new List<int>();
				for (int J = I + 1; J < Output.Count; J++)
				{
					int Indent;
					string DepKind, Dep;
					SplitLine(Output[J], out Indent, out DepKind, out Dep);
					if (Indent <= Level) break;
					if (Indent == Level + 2) Section = DepKind;
					if (Indent != Level + 4) continue;
					if (Section == "Static" && DepKind == "File")
						Source = Dep;
					else if (Section == "Dynamic" && DepKind == "File" || Section == "Static" && DepKind == "Object") // The latter is a .pch.
					{
						int Id;
						if (!Ids.TryGetValue(Dep, out Id))
						{
							Ids[Dep] = Id = Ids.Count;
							FileLines.Append("F\t" + Dep + "\n");
						}
						Deps.Add(Id);
					}
					else if (Section != "PreBuild" && DepKind != "Compiler")
						Usable = false;
				}
				if (Source == null || !Usable) continue;
				string PchObject;
				bool IsPch = PchObjects.TryGetValue(Name, out PchObject);
				Lines.Append("C\t" + (IsPch ? PchObject : Name) + "\t" + Source + "\t" + Dir + "\t" + string.Join(" ", Deps) + "\t" + (IsPch ? Name : "") + "\n");
				Count++;
			}
			// For a look when something is rebuilt for no visible reason.
			File.WriteAllText(BffPath + ".deps.txt", string.Join("\n", Output));
			File.WriteAllText(Manifest, FileLines.ToString() + Lines);
			return Count;
		}
	}
}
