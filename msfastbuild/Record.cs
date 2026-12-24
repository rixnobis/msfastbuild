// Record.cs - asks MSBuild for its command lines and writes the .bff from them (-x).
//
// MSBuild runs over the solution once with fbtrack.exe in place of the tools. fbtrack writes down how it was called and does
// nothing else, so custom build steps, generated headers, property sheets and item types msfastbuild has never heard of are
// MSBuild's business, and the options are the ones it uses. What can't be expressed here has no node; MSBuild builds it
// in the pass after FASTBuild.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace msfastbuild
{
	public static class Record
	{
		static readonly StringComparer NoCase = StringComparer.OrdinalIgnoreCase;

		class Call
		{
			public string Tool = "", Real = "", Cwd = "";
			public readonly List<string> Env = new List<string>();
			public readonly List<string> Args = new List<string>();
		}

		class Source
		{
			public string File, Object, Node;
		}

		// One ObjectList: files that share everything but their names.
		class Compile
		{
			public string Compiler, Options, Dir, Prefix, Extension, Pch = "", PchObject = "", PchSource = "";
			public bool IsPch, IsRc;
			public readonly List<Source> Sources = new List<Source>();
		}

		class Final
		{
			public string Output, Import, Tool, Options, Kind, Env;
			public readonly List<string> Inputs = new List<string>();
			public string Node;
		}

		static readonly StringBuilder Bff = new StringBuilder();
		static readonly Dictionary<string, string> Compilers = new Dictionary<string, string>(NoCase);
		static int Written;
		static readonly List<string> Skipped = new List<string>();

		// Properties for the recording pass. Without file tracking nothing counts as up to date, so every call is seen.
		// Commands around the link want its result, and there is none yet.
		public const string Properties = " /p:TrackFileAccess=false /p:PreLinkEventUseInBuild=false /p:PostBuildEventUseInBuild=false";

		public static bool Write(string Dir, string BffPath, bool Z7)
		{
			var Calls = Directory.GetFiles(Dir, "*.rec").OrderBy(f => f, StringComparer.Ordinal).Select(Read).ToList();
			var Compiles = new Dictionary<string, Compile>();
			var Objects = new Dictionary<string, Source>(NoCase);
			var Finals = new List<Final>();
			foreach (Call C in Calls)
			{
				try
				{
					switch (Path.GetFileNameWithoutExtension(C.Tool).ToLowerInvariant())
					{
						case "cl": case "clang-cl": AddCompile(C, Z7, Compiles, Objects); break;
						case "rc": case "llvm-rc": AddResource(C, Compiles, Objects); break;
						default: AddFinal(C, Finals); break;
					}
				}
				catch (NotSupportedException E)
				{
					Skipped.Add(E.Message);
				}
			}
			if (Compiles.Count == 0)
			{
				Report(0, 0);
				return false;
			}

			// A program may link only some objects of a call, so lists are split by who uses the objects.
			var UsedBy = new Dictionary<string, string>(NoCase);
			for (int I = 0; I < Finals.Count; I++)
				foreach (string Input in Finals[I].Inputs.Select(p => p.Split('|').FirstOrDefault(Objects.ContainsKey)).Where(p => p != null).Distinct(NoCase))
					UsedBy[Input] = (UsedBy.ContainsKey(Input) ? UsedBy[Input] : "") + "," + I;
			var Lists = new List<string>();
			var Made = new HashSet<string>(NoCase);
			foreach (Compile C in Compiles.Values.OrderByDescending(c => c.IsPch))
				foreach (var Group in C.Sources.GroupBy(s => UsedBy.ContainsKey(s.Object) ? UsedBy[s.Object] : ""))
				{
					var Files = Group.Where(s => Made.Add(s.Object)).ToList();
					if (Files.Count == 0) continue;
					string Node = "objects_" + Lists.Count;
					Lists.Add(Node);
					Files.ForEach(s => s.Node = Node);
					WriteList(Node, C, Files);
				}

			// Libraries before the programs that link them.
			var MadeBy = new Dictionary<string, Final>(NoCase);
			foreach (Final F in Finals)
			{
				if (MadeBy.ContainsKey(F.Output))
				{
					Skipped.Add(F.Output + " is linked twice");
					F.Output = null;
					continue;
				}
				MadeBy[F.Output] = F;
				if (F.Import != null) MadeBy[F.Import] = F;
			}
			var State = new Dictionary<Final, bool>(); // false while its inputs are being written
			foreach (Final F in Finals.Where(f => f.Output != null))
				WriteFinal(F, MadeBy, Objects, State);

			var Nodes = Finals.Where(f => f.Node != null).Select(f => f.Node).Concat(Lists).ToList();
			Bff.AppendFormat("Alias('all')\n{{\n\t.Targets = {{ {0} }}\n}}\n", string.Join(",", Nodes.Select(Text)));
			Bff.Insert(0, "Settings\n{\n\t.Environment = { " + string.Join(", ", new[] { "SystemRoot", "TMP", "TEMP" }.Select(n => Text(n + "=" + Environment.GetEnvironmentVariable(n)))) + " }\n}\n\n");
			string Content = Bff.ToString();
			if (!string.IsNullOrEmpty(msfastbuild.CommandLineOptions.Drive))
			{
				if (!DriveMap.Mount(msfastbuild.CommandLineOptions.Drive, BffPath))
					return false;
				Content = DriveMap.ToDrive(Content, Esc);
			}
			// Unchanged text keeps its time, or FASTBuild would read it again.
			if (!File.Exists(BffPath) || File.ReadAllText(BffPath) != Content)
				File.WriteAllText(BffPath, Content);
			Report(Objects.Count, Finals.Count(f => f.Node != null));
			return true;
		}

		static void Report(int Objects, int Finals)
		{
			Console.WriteLine("MSBuild asked for " + Objects + " objects, " + Finals + " libraries and programs that FASTBuild can make.");
			foreach (string S in Skipped)
				Console.WriteLine("Left to MSBuild: " + S);
		}

		static Call Read(string Name)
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
					case "env": C.Env.Add(Value); break;
					case "arg": C.Args.Add(Value); break;
				}
			}
			return C;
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
		static readonly string[] ClPaths = { "external:I", "ifcOutput", "ifcSearchDir", "sourceDependencies:directives", "sourceDependencies", "doc", "imsvc", "AI", "FI", "FU", "Fd", "Fp", "Fa", "FR", "Fr", "Fm", "Fe", "Fi", "I" };

		static void AddCompile(Call C, bool Z7, Dictionary<string, Compile> Compiles, Dictionary<string, Source> Objects)
		{
			var Options = new List<string>();
			var Files = new List<string>();
			string Fo = "", Fp = null;
			bool Create = false, Use = false, Language = false;
			for (int I = 0; I < C.Args.Count; I++)
			{
				string A = C.Args[I];
				if (!IsOption(A)) { Files.Add(Rooted(C, A)); continue; }
				if (Is(A, "Fo")) { Fo = After(A, "Fo"); continue; }
				if (Is(A, "MP") || Is(A, "errorReport") || Is(A, "FS")) continue;
				if (Is(A, "Yc")) Create = true;
				if (Is(A, "Yu")) Use = true;
				if (A.Length == 3 && (Is(A, "TP") || Is(A, "TC"))) Language = true;
				if (Is(A, "interface") || Is(A, "internalPartition") || Is(A, "exportHeader") || Is(A, "scanDependencies") || Is(A, "clr"))
					throw new NotSupportedException(A + " in " + C.Cwd);
				if (Z7 && A.Length == 3 && (Is(A, "Zi") || Is(A, "ZI"))) A = "/Z7";
				string Name = ClPaths.FirstOrDefault(n => Is(A, n));
				if (Name != null && !(Name == "FR" && A.Length == 3))
				{
					string Value = After(A, Name);
					bool Apart = Value.Length == 0 && I + 1 < C.Args.Count && !Name.StartsWith("F");
					if (Apart) Value = C.Args[++I];
					if (Name == "FI" && !File.Exists(Rooted(C, Value))) { Options.Add(Quote(A)); continue; } // Found through /I.
					if (Value.Length > 0) Value = Rooted(C, Value);
					if (Name == "Fp") Fp = Value;
					if (Apart) { Options.Add(A); Options.Add(Quote(Value)); }
					else Options.Add(Quote(A.Substring(0, 1 + Name.Length) + (A.Length > 1 + Name.Length && A[1 + Name.Length] == ':' ? ":" : "") + Value));
					continue;
				}
				if ((A == "/D" || A == "-D" || A == "/U" || A == "-U") && I + 1 < C.Args.Count) { Options.Add(A); A = C.Args[++I]; }
				Options.Add(Quote(A));
			}
			Options.Add("/FS");
			foreach (string File_ in Files)
			{
				string Stem = Path.GetFileNameWithoutExtension(File_), Object = Fo.Length == 0 ? Rooted(C, Stem + ".obj") : Fo.EndsWith("\\") || Fo.EndsWith("/") ? Rooted(C, Fo + Stem + ".obj") : Rooted(C, Fo);
				string Text_ = string.Join(" ", Options) + (Language ? "" : Path.GetExtension(File_).ToLowerInvariant() == ".c" ? " /TC" : " /TP");
				string Name = Path.GetFileName(Object);
				int At = Name.IndexOf(Stem, StringComparison.OrdinalIgnoreCase);
				if (At < 0 && !Create)
				{
					Skipped.Add(Object + " is named unlike its source");
					continue;
				}
				var N = new Compile { Compiler = CompilerNode(C, false), Options = Text_, Dir = Path.GetDirectoryName(Object) + "\\", IsPch = Create,
					Prefix = Create ? "" : Name.Substring(0, At), Extension = Create ? "" : Name.Substring(At + Stem.Length), Pch = Create || Use ? Fp ?? "" : "" };
				if (Create)
				{
					if (Fp == null) { Skipped.Add(File_ + " makes a precompiled header without /Fp"); continue; }
					N.PchObject = Object; N.PchSource = File_;
				}
				Add(N, new Source { File = File_, Object = Object }, Compiles, Objects);
			}
		}

		static void AddResource(Call C, Dictionary<string, Compile> Compiles, Dictionary<string, Source> Objects)
		{
			var Options = new List<string>();
			string File_ = null, Object = null;
			for (int I = 0; I < C.Args.Count; I++)
			{
				string A = C.Args[I];
				if (!IsOption(A)) { File_ = Rooted(C, A); continue; }
				if (Is(A, "fo") || Is(A, "Fo") || Is(A, "FO"))
				{
					string Value = After(A, "fo");
					Object = Rooted(C, Value.Length > 0 ? Value : C.Args[++I]);
				}
				else if (Is(A, "I") || Is(A, "i"))
				{
					string Value = After(A, "I");
					Options.Add("/I"); Options.Add(Quote(Rooted(C, Value.Length > 0 ? Value : C.Args[++I])));
				}
				else
				{
					Options.Add(Quote(A));
					if (A.Length == 2 && "dDuU".IndexOf(A[1]) >= 0 && I + 1 < C.Args.Count) Options.Add(Quote(C.Args[++I]));
				}
			}
			if (File_ == null) return;
			string Stem = Path.GetFileNameWithoutExtension(File_);
			if (Object == null) Object = Path.ChangeExtension(File_, ".res");
			string Name = Path.GetFileName(Object);
			int At = Name.IndexOf(Stem, StringComparison.OrdinalIgnoreCase);
			if (At < 0)
				throw new NotSupportedException(Object + " is named unlike its source");
			// rc looks for included files in its working directory first.
			Options.Insert(0, "/I " + Quote(C.Cwd));
			Add(new Compile { Compiler = CompilerNode(C, true), Options = string.Join(" ", Options), Dir = Path.GetDirectoryName(Object) + "\\", Prefix = Name.Substring(0, At), Extension = Name.Substring(At + Stem.Length), IsRc = true },
				new Source { File = File_, Object = Object }, Compiles, Objects);
		}

		static void Add(Compile C, Source S, Dictionary<string, Compile> Compiles, Dictionary<string, Source> Objects)
		{
			if (Objects.ContainsKey(S.Object))
			{
				if (!NoCase.Equals(Objects[S.Object].File, S.File))
					Skipped.Add(S.Object + " is made from two sources, the second is " + S.File);
				return;
			}
			string Key = string.Join("\n", C.Compiler, C.Options, C.Dir, C.Prefix, C.Extension, C.Pch, C.PchObject);
			Compile Known;
			if (!Compiles.TryGetValue(Key, out Known))
				Compiles[Key] = Known = C;
			Known.Sources.Add(S);
			Objects[S.Object] = S;
		}

		static readonly string[] LinkPaths = { "OUT:", "IMPLIB:", "PDB:", "PDBSTRIPPED:", "MAP:", "DEF:", "ILK:", "LIBPATH:", "MANIFESTFILE:", "MANIFESTINPUT:", "LTCGOUT:", "PGD:", "NATVIS:", "STUB:", "IDLOUT:", "WINMDFILE:", "SOURCELINK:" };

		static void AddFinal(Call C, List<Final> Finals)
		{
			bool Lib = Path.GetFileNameWithoutExtension(C.Tool).ToLowerInvariant().Contains("lib");
			var F = new Final { Tool = C.Real, Kind = Lib ? "Library" : "Executable", Env = string.Join(", ", C.Env.Select(Text)) };
			var Options = new List<string>();
			var Names = new List<string>();
			var Dirs = new List<string> { C.Cwd };
			foreach (string A in C.Args)
			{
				if (!IsOption(A)) { Names.Add(A); continue; }
				string Upper = A.ToUpperInvariant();
				if (Upper.StartsWith("/ERRORREPORT")) continue;
				if (Upper == "/DLL" || Upper == "-DLL") F.Kind = "DLL";
				string Name = LinkPaths.FirstOrDefault(n => string.Compare(A, 1, n, 0, n.Length, StringComparison.OrdinalIgnoreCase) == 0);
				if (Name == null) { Options.Add(Quote(A)); continue; }
				string Value = Rooted(C, A.Substring(1 + Name.Length).Trim('"'));
				if (Name == "OUT:") { F.Output = Value; continue; }
				if (Name == "IMPLIB:") F.Import = Value;
				if (Name == "LIBPATH:") Dirs.Add(Value);
				Options.Add(Quote("/" + Name + Value));
			}
			if (F.Output == null)
				throw new NotSupportedException(C.Tool + " without /OUT in " + C.Cwd);
			if (F.Import == null && F.Kind == "DLL")
				F.Import = Path.ChangeExtension(F.Output, ".lib");
			F.Options = string.Join(" ", Options);
			// Kept as the places it could be; which one is known when all calls are read.
			foreach (string Name in Names)
				F.Inputs.Add(Path.IsPathRooted(Name) || Dirs.Count == 1 || Name.IndexOfAny(new[] { '\\', '/' }) >= 0 ? Rooted(C, Name) + "|" + Name : string.Join("|", Dirs.Select(d => Path.GetFullPath(Path.Combine(d, Name)))) + "|" + Name);
			Finals.Add(F);
		}

		static void WriteFinal(Final F, Dictionary<string, Final> MadeBy, Dictionary<string, Source> Objects, Dictionary<Final, bool> State)
		{
			if (State.ContainsKey(F)) return;
			State[F] = false;
			var Nodes = new List<string>();
			var Plain = new List<string>();
			foreach (string Input in F.Inputs)
			{
				string[] Places = Input.Split('|');
				string Found = null;
				foreach (string Place in Places.Take(Places.Length - 1))
				{
					Source S;
					Final Maker;
					if (Objects.TryGetValue(Place, out S))
						Found = S.Node;
					else if (MadeBy.TryGetValue(Place, out Maker) && Maker != F)
					{
						WriteFinal(Maker, MadeBy, Objects, State);
						if (!State[Maker] || Maker.Node == null)
						{
							Skipped.Add(F.Output + ", it needs " + Place);
							State[F] = true;
							return;
						}
						Found = Maker.Node;
					}
					if (Found != null) break;
				}
				if (Found != null)
				{
					if (!Nodes.Contains(Found)) Nodes.Add(Found);
					continue;
				}
				string File_ = Places.Take(Places.Length - 1).FirstOrDefault(File.Exists);
				if (File_ == null && !Places.Last().EndsWith(".lib", StringComparison.OrdinalIgnoreCase))
				{
					Skipped.Add(F.Output + ", it needs " + Places.Last() + ", which another step makes");
					State[F] = true;
					return;
				}
				if (File_ != null && !File_.EndsWith(".lib", StringComparison.OrdinalIgnoreCase)) Nodes.Add(File_);
				else Plain.Add(Quote(File_ ?? Places.Last()));
			}
			F.Node = "final_" + Written++;
			string Options = "\"%1\" /OUT:\"%2\" " + F.Options + (Plain.Count > 0 ? " " + string.Join(" ", Plain) : "");
			Bff.AppendFormat("{0}({1})\n{{\n", F.Kind, Text(F.Node));
			if (F.Kind == "Library")
			{
				// FASTBuild wants a compiler here also when the library is made of objects compiled elsewhere.
				Bff.AppendFormat("\t.Compiler = {0}\n\t.CompilerOptions = '\"%1\" /Fo\"%2\" /c'\n\t.CompilerOutputPath = {1}\n", Text(Compilers.Values.First()), Text(Path.GetDirectoryName(F.Output) + "\\"));
				Bff.AppendFormat("\t.Librarian = {0}\n\t.LibrarianOptions = {1}\n\t.LibrarianOutput = {2}\n\t.LibrarianAdditionalInputs = {{ {3} }}\n", Text(F.Tool), Text(Options), Text(F.Output), string.Join(", ", Nodes.Select(Text)));
			}
			else
				Bff.AppendFormat("\t.Linker = {0}\n\t.LinkerOptions = {1}\n\t.LinkerOutput = {2}\n\t.Libraries = {{ {3} }}\n", Text(F.Tool), Text(Options), Text(F.Output), string.Join(", ", Nodes.Select(Text)));
			Bff.AppendFormat("\t.Environment = {{ {0} }}\n}}\n\n", F.Env);
			State[F] = true;
		}

		static void WriteList(string Node, Compile C, List<Source> Files)
		{
			Bff.AppendFormat("ObjectList({0})\n{{\n\t.Compiler = {1}\n", Text(Node), Text(C.Compiler));
			if (C.IsPch)
			{
				Bff.AppendFormat("\t.PCHInputFile = {0}\n\t.PCHOutputFile = {1}\n\t.PCHOptions = {2}\n", Text(C.PchSource), Text(C.Pch), Text("\"%1\" /Fo" + "\"" + C.PchObject + "\" " + C.Options));
				Bff.AppendFormat("\t.CompilerOptions = {0}\n}}\n\n", Text("\"%1\" /Fo\"%2\" /c"));
				return;
			}
			Bff.AppendFormat("\t.CompilerOptions = {0}\n", Text((C.IsRc ? C.Options + " /fo\"%2\" \"%1\"" : "\"%1\" /Fo\"%2\" " + C.Options)));
			Bff.AppendFormat("\t.CompilerOutputPath = {0}\n\t.CompilerOutputExtension = {1}\n", Text(C.Dir), Text(C.Extension));
			if (C.Prefix.Length > 0) Bff.AppendFormat("\t.CompilerOutputPrefix = {0}\n", Text(C.Prefix));
			if (C.Pch.Length > 0) Bff.AppendFormat("\t.PCHOutputFile = {0}\n", Text(C.Pch));
			Bff.AppendFormat("\t.CompilerInputFiles = {{ {0} }}\n}}\n\n", string.Join(",\n\t\t", Files.Select(f => Text(f.File))));
		}

		static string CompilerNode(Call C, bool IsRc)
		{
			string Env = string.Join(",\n\t\t", C.Env.Select(Text)), Key = C.Real + "\n" + Env, Name;
			if (Compilers.TryGetValue(Key, out Name))
				return Name;
			Compilers[Key] = Name = (IsRc ? "rc_" : "cc_") + Compilers.Count;
			Bff.AppendFormat("Compiler('{0}')\n{{\n\t.Executable = {1}\n\t.Environment = {{ {2} }}\n{3}}}\n\n", Name, Text(C.Real), Env, msfastbuild.CompilerFiles(C.Real, IsRc));
			return Name;
		}

		static string Esc(string S)
		{
			return S.Replace("^", "^^").Replace("'", "^'").Replace("$", "^$");
		}

		static string Text(string S)
		{
			return "'" + Esc(S) + "'";
		}

		// For FASTBuild, which takes every \" for an escaped quote, also after another backslash.
		static string Quote(string Arg)
		{
			if (Arg.Length > 0 && Arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return Arg;
			if (Arg.EndsWith("\\")) Arg = Arg.TrimEnd('\\') + "/";
			return "\"" + Arg.Replace("\"", "\\\"") + "\"";
		}
	}
}
