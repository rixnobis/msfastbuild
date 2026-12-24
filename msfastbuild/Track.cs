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

		// Project directory and tracking directory, for every project, also those FASTBuild leaves to MSBuild.
		public static readonly HashSet<string> Projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public static bool Run(string FBuild, string BffPath, string MSBuild, string Target, string Config, string Platform)
		{
			string Manifest = BffPath + ".track.txt";
			int Count = WriteManifest(FBuild, BffPath, Manifest);
			if (Count < 0)
				return false;
			Console.WriteLine("Tracking " + Count + " objects through MSBuild");
			return RunMSBuild(Manifest, null, null, MSBuild, Target, Config, Platform);
		}

		// With a manifest, fbtrack stands in for the tools and passes on what FASTBuild made. With a directory for calls it only
		// writes down how the tools are called. With neither, this is a plain build.
		public static bool RunMSBuild(string Manifest, string Calls, string Targets, string MSBuild, string Target, string Config, string Platform)
		{
			string Arguments = "\"" + Target + "\" /m /nr:false /nologo /v:m \"/p:Configuration=" + Config + "\" \"/p:Platform=" + Platform + "\"";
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
			string ToolDir = Path.Combine(Here, "fbtrack");
			Directory.CreateDirectory(ToolDir);
			foreach (string Tool in Tools.Keys.Concat(new[] { "cl.exe", "link.exe", "lib.exe", "rc.exe", "clang-cl.exe", "lld-link.exe", "llvm-lib.exe", "llvm-rc.exe" }).Distinct(StringComparer.OrdinalIgnoreCase))
				File.Copy(Stub, Path.Combine(ToolDir, Tool), true);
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

			int Count = 0, Level = 0;
			string Object = null, Source = null, Section = "";
			bool Usable = false;
			var Deps = new List<int>();
			Action Flush = () =>
			{
				string Dir;
				if (Object != null && Source != null && Usable && FindDir(Object, out Dir))
				{
					string PchObject;
					bool IsPch = PchObjects.TryGetValue(Object, out PchObject);
					Lines.Append("C\t" + (IsPch ? PchObject : Object) + "\t" + Source + "\t" + Dir + "\t" + string.Join(" ", Deps) + "\t" + (IsPch ? Object : "") + "\n");
					Count++;
				}
				Object = null;
			};

			var Kept = new StringBuilder(); // For a look when something is rebuilt for no visible reason.
			using (Process P = Process.Start(Info))
			{
				string Line;
				while ((Line = P.StandardOutput.ReadLine()) != null)
				{
					Kept.Append(Line + "\n");
					string Text = Line.TrimStart(' ');
					int Indent = Line.Length - Text.Length;
					int Space = Text.IndexOf(' ');
					string Kind = Space < 0 ? Text : Text.Substring(0, Space);
					string Name = Space < 0 ? "" : DriveMap.FromDrive(Text.Substring(Space + 1));

					if (Object != null && Indent <= Level)
						Flush();
					if (Object != null)
					{
						if (Indent == Level + 2)
							Section = Text;
						else if (Indent == Level + 4 && Section == "Static" && Kind == "File")
							Source = Name;
						else if (Indent == Level + 4 && (Section == "Dynamic" && Kind == "File" || Section == "Static" && Kind == "Object")) // The latter is a .pch.
						{
							int Id;
							if (!Ids.TryGetValue(Name, out Id))
							{
								Ids[Name] = Id = Ids.Count;
								FileLines.Append("F\t" + Name + "\n");
							}
							Deps.Add(Id);
						}
						else if (Indent == Level + 4 && Section != "PreBuild" && Kind != "Compiler")
							Usable = false;
						continue;
					}
					if (Kind == "Object")
					{
						Object = Name; Level = Indent; Source = null; Usable = true; Section = "";
						Deps.Clear();
					}
					else if ((Kind == "Exe" || Kind == "DLL" || Kind == "Library") && Name.Length > 0)
					{
						string Dir;
						if (FindDir(Name, out Dir))
							Lines.Append("O\t" + Name + "\t" + Dir + "\n");
					}
				}
				Flush();
				P.WaitForExit();
				if (P.ExitCode != 0)
				{
					Console.WriteLine("FBuild -showdeps failed with " + P.ExitCode + ".");
					return -1;
				}
			}
			File.WriteAllText(BffPath + ".deps.txt", Kept.ToString());
			File.WriteAllText(Manifest, FileLines.ToString() + Lines);
			return Count;
		}
	}
}
