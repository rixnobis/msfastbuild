// Track.cs - writes down for fbtrack what FASTBuild or ninja made, and from what. MSBuild writes its own tracking files then.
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
		// FASTBuild's node for a precompiled header is the .pch; MSBuild knows it by the object made with it.
		static readonly Dictionary<string, string> PchObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		// The .pdb files the projects ask for with /Zi, and a compiler to make them. Built with /Z7 (-z), nothing writes them, and
		// MSBuild misses them as outputs; it also deletes a .pch whose .pdb is gone.
		public static readonly Dictionary<string, string> Pdbs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		public static void MakePdbs()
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

		// The manifest for a build that didn't go through FASTBuild.
		public static string WriteManifest(Plan P, Dictionary<string, List<string>> Includes, string Output)
		{
			var Ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var FileLines = new StringBuilder();
			var Lines = new StringBuilder();
			foreach (Step S in P.Steps)
			{
				if (!S.Compiles) { Lines.Append("O\t" + S.Output + "\t" + S.Call + "\n"); continue; }
				List<string> Files;
				if (!Includes.TryGetValue(S.Output, out Files)) continue; // Resources always go to the real rc.
				if (Files.Any(IsImport)) { File.AppendAllText(Imports, S.Output + "\n"); continue; }
				var Deps = new List<int>();
				foreach (string F in Files.Concat(S.AllInputs.Skip(1)).Concat(S.Reads))
				{
					int Id;
					if (!Ids.TryGetValue(F, out Id))
					{
						Ids[F] = Id = Ids.Count;
						FileLines.Append("F\t" + F + "\n");
					}
					Deps.Add(Id);
				}
				Lines.Append("C\t" + S.Output + "\t" + S.Inputs[0] + "\t" + string.Join(" ", Deps) + "\t" + (S.Kind == StepKind.Precompile ? S.Precompiled : "") + "\t" + S.Call + "\n");
			}
			return Save(Output, FileLines, Lines);
		}

		// What each object in it was made from.
		public static Dictionary<string, List<string>> ReadManifest(string Name)
		{
			var Files = new List<string>();
			var Result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
			foreach (string Line in File.ReadLines(Name))
			{
				string[] P = Line.Split('\t');
				if (P[0] == "F") Files.Add(P[1]);
				else if (P[0] == "C") Result[P[1]] = P[3].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(d => Files[int.Parse(d)]).ToList();
			}
			return Result;
		}

		// Objects with #import. The compiler names the headers it makes of a type library, but not the library, so nobody here sees
		// that it changed. From the next build on they are left to MSBuild, which watches what the compiler reads.
		public static string Imports;

		static bool IsImport(string Name)
		{
			return Name.EndsWith(".tlh", StringComparison.OrdinalIgnoreCase) || Name.EndsWith(".tli", StringComparison.OrdinalIgnoreCase);
		}

		static string Save(string Output, StringBuilder Files, StringBuilder Lines)
		{
			File.WriteAllText(Output + ".track.txt", Files.ToString() + Lines);
			return Output + ".track.txt";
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
		public static string WriteManifest(Plan Built, string FBuild, string BffPath)
		{
			foreach (Step S in Built.Steps.Where(s => s.Kind == StepKind.Precompile))
				PchObjects[S.Precompiled] = S.Output;
			var Calls = Built.Steps.ToDictionary(s => s.Output, s => s.Call, StringComparer.OrdinalIgnoreCase);
			var Reads = Built.Steps.Where(s => s.Reads.Count > 0).ToDictionary(s => s.Precompiled != null && s.Kind == StepKind.Precompile ? s.Precompiled : s.Output, s => s.Reads, StringComparer.OrdinalIgnoreCase);
			var Info = new ProcessStartInfo(FBuild, "-config \"" + BffPath + "\" -showdeps all");
			Info.UseShellExecute = false;
			Info.RedirectStandardOutput = true;
			Info.StandardOutputEncoding = BffWriter.Ansi;
			Info.WorkingDirectory = Path.GetDirectoryName(BffPath);

			var Ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var FileLines = new StringBuilder();
			var Lines = new StringBuilder();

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
					return null;
				}
			}

			// A node is listed in full where it comes up first, which for a .pch is inside its first user.
			for (int I = 0; I < Output.Count; I++)
			{
				int Level;
				string Kind, Name, Call;
				SplitLine(Output[I], out Level, out Kind, out Name);
				if (Name.Length == 0) continue;
				if (Kind == "Exe" || Kind == "DLL" || Kind == "Library")
				{
					if (Calls.TryGetValue(Name, out Call)) Lines.Append("O\t" + Name + "\t" + Call + "\n");
					continue;
				}
				if (Kind != "Object") continue;

				string Source = null, Section = "";
				bool Usable = true, Imported = false;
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
						Imported |= IsImport(Dep);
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
				List<string> More;
				if (Reads.TryGetValue(Name, out More))
					foreach (string Dep in More)
					{
						int Id;
						if (!Ids.TryGetValue(Dep, out Id))
						{
							Ids[Dep] = Id = Ids.Count;
							FileLines.Append("F\t" + Dep + "\n");
						}
						Deps.Add(Id);
					}
				string PchObject;
				bool IsPch = PchObjects.TryGetValue(Name, out PchObject);
				if (Imported) { File.AppendAllText(Imports, (IsPch ? PchObject : Name) + "\n"); continue; }
				if (!Calls.TryGetValue(IsPch ? PchObject : Name, out Call)) continue;
				Lines.Append("C\t" + (IsPch ? PchObject : Name) + "\t" + Source + "\t" + string.Join(" ", Deps) + "\t" + (IsPch ? Name : "") + "\t" + Call + "\n");
				Count++;
			}
			// For a look when something is rebuilt for no visible reason.
			File.WriteAllText(BffPath + ".deps.txt", string.Join("\n", Output));
			Console.WriteLine("Tracking " + Count + " objects through MSBuild");
			return Save(BffPath, FileLines, Lines);
		}
	}
}
