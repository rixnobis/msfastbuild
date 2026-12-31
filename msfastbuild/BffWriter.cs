// BffWriter.cs - writes a Plan as a .bff file for FASTBuild.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace msfastbuild
{
	public class BffWriter
	{
		static readonly StringComparer NoCase = StringComparer.OrdinalIgnoreCase;
		readonly StringBuilder Bff = new StringBuilder();
		readonly Dictionary<string, string> Compilers = new Dictionary<string, string>(NoCase);
		readonly Dictionary<string, string> NodeOf = new Dictionary<string, string>(NoCase); // by output file

		// Whether FASTBuild looks for headers itself when it asks its cache. Its way of reading them is simpler than the compiler's.
		public bool LightCache;

		// It knows only the directories in /I and the names in the text, so what it can't find is left to the compiler.
		bool Light(Step S)
		{
			return LightCache && S.Kind == StepKind.Compile && S.Precompiled == null && OnlyHere(S).Length == 0
				&& Path.GetFileName(S.Tool).Equals("cl.exe", StringComparison.OrdinalIgnoreCase)
				// A name of a header, for #include NAME.
				&& !S.Options.Any(o => Regex.IsMatch(o, "=\\\\?(<.*>|\".*([\\\\/]|\\.[A-Za-z][\\w+]*).*\")$"));
		}

		// How FASTBuild names an output: a directory, then prefix, the source's name and the rest.
		class Naming { public string Dir, Prefix, Extension; }

		public static bool CanWrite(Step S, Plan P)
		{
			string Bad = S.Outputs.Concat(S.AllInputs).Concat(S.Options).Concat(S.SystemLibraries).Concat(S.Environment.Where(e => Record.Lists.Contains(e.Split('=')[0]))).FirstOrDefault(t => !IsAnsi(t) || Regex.IsMatch(t, "%[1-9]"));
			if (Bad != null)
				P.Skipped.Add(S.Output + ": FASTBuild can't read " + (Bad.Length > 200 ? "its include or library directories" : Bad));
			else if ((S.Kind == StepKind.Compile || S.Kind == StepKind.Resource) && NameOf(S) == null)
				P.Skipped.Add(S.Output + " is not named after its source");
			else
				return true;
			return false;
		}

		// FASTBuild knows only bytes and gives them to Windows, which takes them for its ANSI code page. So the file is written in that.
		public static readonly Encoding Ansi = Encoding.Default.CodePage == 65001 ? new UTF8Encoding(false) : Encoding.Default;

		public static bool IsAnsi(string S)
		{
			return S.All(IsAnsi);
		}

		static bool IsAnsi(char C)
		{
			if (C < 128) return true;
			// In some code pages the second byte of a character can be a backslash.
			byte[] Bytes = Ansi.GetBytes(new[] { C });
			return Bytes.All(b => b >= 128) && Ansi.GetString(Bytes) == C.ToString();
		}

		static Naming NameOf(Step S)
		{
			string Stem = Path.GetFileNameWithoutExtension(S.Inputs[0]), Name = Path.GetFileName(S.Output);
			int At = Name.IndexOf(Stem, StringComparison.OrdinalIgnoreCase);
			return At < 0 ? null : new Naming { Dir = Path.GetDirectoryName(S.Output) + "\\", Prefix = Name.Substring(0, At), Extension = Name.Substring(At + Stem.Length) };
		}

		public string Write(Plan P)
		{
			Bff.Append("Settings\n{\n\t.Environment = { " + string.Join(", ", new[] { "SystemRoot", "TMP", "TEMP" }.Select(n => Text(n + "=" + Environment.GetEnvironmentVariable(n)))) + " }\n}\n\n");

			// An ObjectList is linked whole, so objects used by different programs go into different lists.
			var UsedBy = new Dictionary<string, string>(NoCase);
			for (int I = 0; I < P.Steps.Count; I++)
				if (!P.Steps[I].Compiles)
					foreach (string Input in P.Steps[I].Inputs.Distinct(NoCase))
						UsedBy[Input] = (UsedBy.ContainsKey(Input) ? UsedBy[Input] : "") + "," + I;

			// The linker takes objects in the order of the project, which can matter for constructors. So a list is only as long as
			// its members follow each other there.
			var Place = new Dictionary<string, int>(NoCase);
			var Run = new Dictionary<string, int>(NoCase);
			var Compiles = P.Steps.Where(s => s.Kind == StepKind.Compile || s.Kind == StepKind.Resource).ToDictionary(s => s.Output, NoCase);
			int Runs = 0;
			foreach (Step Link in P.Steps.Where(s => !s.Compiles))
			{
				string Last = null;
				foreach (string Input in Link.Inputs.Where(i => Compiles.ContainsKey(i) && !Place.ContainsKey(i)))
				{
					string This = ListOf(Compiles[Input], UsedBy);
					if (This != Last) Runs++;
					Last = This;
					Place[Input] = Place.Count;
					Run[Input] = Runs;
				}
			}

			foreach (Step S in P.Steps.Where(s => s.Kind == StepKind.Precompile))
				WritePrecompile(S);
			foreach (var Group in Compiles.Values.OrderBy(s => Place.ContainsKey(s.Output) ? Place[s.Output] : int.MaxValue).ThenBy(s => s.Output, NoCase)
				.GroupBy(s => ListOf(s, UsedBy) + "\n" + (Run.ContainsKey(s.Output) ? Run[s.Output] : 0)))
				WriteObjects(Group.ToList());
			foreach (Step S in P.Steps.Where(s => !s.Compiles))
				WriteLink(S);
			Bff.AppendFormat("Alias('all')\n{{\n\t.Targets = {{ {0} }}\n}}\n", string.Join(",", NodeOf.Values.Distinct().Select(Text)));
			return Bff.ToString();
		}

		// After Write: the names to give FASTBuild for building only these steps and what they need.
		public IEnumerable<string> NodesOf(IEnumerable<Step> Steps)
		{
			return Steps.Select(s => NodeOf[s.Output]).Distinct();
		}

		// Objects can be in one list when this is the same for them.
		string ListOf(Step S, Dictionary<string, string> UsedBy)
		{
			Naming N = NameOf(S);
			return string.Join("\n", Compiler(S), AllOptions(S), N.Dir, N.Prefix, N.Extension, S.Precompiled, UsedBy.ContainsKey(S.Output) ? UsedBy[S.Output] : "");
		}

		string NewNode(Step S)
		{
			// Named after its first file, not counted: FASTBuild builds again what comes under another name.
			string Node = S.Kind.ToString().ToLowerInvariant() + "_" + Program.Name(S.Output.ToLowerInvariant());
			foreach (string O in S.Outputs) NodeOf[O] = Node;
			return Node;
		}

		void WritePrecompile(Step S)
		{
			string Compiler_ = Compiler(S), Node = NewNode(S);
			Bff.AppendFormat("ObjectList({0})\n{{\n\t.Compiler = {1}\n\t.PCHInputFile = {2}\n\t.PCHOutputFile = {3}\n\t.PCHOptions = {4}\n\t.CompilerOptions = {5}\n{6}}}\n\n",
				Text(Node), Text(Compiler_), Text(S.Inputs[0]), Text(S.Precompiled), Text("\"%1\" /Fo\"" + S.Output + "\" " + Options(S)), Text("\"%1\" /Fo\"%2\" /c"), OnlyHere(S));
		}

		// cl's options for files beside the object.
		static readonly string[] More = { "FA", "Fa", "FR", "Fr", "Fi", "doc", "sourceDependencies", "analyze:log" };

		// Another machine and the cache only give back the object, and don't know what else it depends on.
		static string OnlyHere(Step S)
		{
			bool Is = S.Reads.Count > 0 || S.Kind <= StepKind.Compile && S.Options.Any(o => More.Any(m => o.Length > 1 && string.CompareOrdinal(o, 1, m, 0, m.Length) == 0));
			return Is ? "\t.AllowDistribution = false\n\t.AllowCaching = false\n" : "";
		}

		void WriteObjects(List<Step> Steps)
		{
			Step S = Steps[0];
			Naming N = NameOf(S);
			string Compiler_ = Compiler(S), Node = NewNode(S);
			foreach (Step Other in Steps) NodeOf[Other.Output] = Node;
			Bff.AppendFormat("ObjectList({0})\n{{\n\t.Compiler = {1}\n\t.CompilerOptions = {2}\n", Text(Node), Text(Compiler_), Text(S.Kind == StepKind.Resource ? Options(S) + " /fo\"%2\" \"%1\"" : "\"%1\" /Fo\"%2\" " + AllOptions(S)));
			Bff.AppendFormat("\t.CompilerOutputPath = {0}\n\t.CompilerOutputExtension = {1}\n", Text(N.Dir), Text(N.Extension));
			if (N.Prefix.Length > 0) Bff.AppendFormat("\t.CompilerOutputPrefix = {0}\n", Text(N.Prefix));
			if (S.Precompiled != null) Bff.AppendFormat("\t.PCHOutputFile = {0}\n", Text(S.Precompiled));
			Bff.Append(OnlyHere(S));
			Bff.AppendFormat("\t.CompilerInputFiles = {{ {0} }}\n}}\n\n", string.Join(",\n\t\t", Steps.Select(s => Text(s.Inputs[0]))));
		}

		void WriteLink(Step S)
		{
			// Libraries from elsewhere stay in the options, where FASTBuild finds them too.
			var Nodes = S.Inputs.Select(i => NodeOf.ContainsKey(i) ? NodeOf[i] : i.EndsWith(".lib", StringComparison.OrdinalIgnoreCase) ? null : i).Where(n => n != null).Distinct(NoCase);
			var Others = S.Inputs.Where(i => !NodeOf.ContainsKey(i) && i.EndsWith(".lib", StringComparison.OrdinalIgnoreCase)).Concat(S.SystemLibraries);
			string Inputs = string.Join(", ", Nodes.Select(Text)), Options_ = "/OUT:\"%2\" " + string.Join(" ", S.Options.Select(Quote)) + " " + (S.LibrariesFirst ? string.Join(" ", Others.Select(Quote)) + " \"%1\"" : "\"%1\" " + string.Join(" ", Others.Select(Quote))), Node = NewNode(S);
			if (S.Kind == StepKind.Library)
			{
				// FASTBuild wants a compiler here also when the library is made of objects compiled elsewhere.
				Bff.AppendFormat("Library({0})\n{{\n\t.Compiler = {1}\n\t.CompilerOptions = '\"%1\" /Fo\"%2\" /c'\n\t.CompilerOutputPath = {2}\n", Text(Node), Text(Compilers.Values.First()), Text(Path.GetDirectoryName(S.Output) + "\\"));
				Bff.AppendFormat("\t.Librarian = {0}\n\t.LibrarianOptions = {1}\n\t.LibrarianOutput = {2}\n\t.LibrarianAdditionalInputs = {{ {3} }}\n", Text(S.Tool), Text(Options_), Text(S.Output), Inputs);
			}
			else // Without LinkerLinkObjects a DLL gets every object of the static libraries and not only what it needs.
				Bff.AppendFormat("{0}({1})\n{{\n\t.Linker = {2}\n\t.LinkerOptions = {3}\n\t.LinkerOutput = {4}\n\t.LinkerLinkObjects = false\n\t.Libraries = {{ {5} }}\n", S.Kind == StepKind.Dll ? "DLL" : "Executable", Text(Node), Text(S.Tool), Text(Options_), Text(S.Output), Inputs);
			Bff.AppendFormat("\t.Environment = {{ {0} }}\n}}\n\n", string.Join(", ", S.Environment.Select(Text)));
		}

		string Compiler(Step S)
		{
			// FASTBuild compiles again when the environment is another one, so what it can't see goes in there.
			IEnumerable<string> Unseen = S.Reads.Count == 0 ? new string[0] : new[] { "MSFB_READS=" + Program.Name(string.Join("|", S.Reads.Select(r => r + File.GetLastWriteTimeUtc(r).Ticks))) };
			string Env = string.Join(",\n\t\t", S.Environment.Concat(Unseen).Select(Text)), Key = S.Tool + "\n" + Env + (Light(S) ? "\nlight" : ""), Name;
			if (Compilers.TryGetValue(Key, out Name))
				return Name;
			// Named after what it is. FASTBuild compiles again what is built with a compiler of another name.
			Compilers[Key] = Name = (S.Kind == StepKind.Resource ? "rc_" : "cc_") + Program.Name(Key);
			Bff.AppendFormat("Compiler('{0}')\n{{\n\t.Executable = {1}\n\t.Environment = {{ {2} }}\n{3}{4}}}\n\n", Name, Text(S.Tool), Env, Light(S) ? "\t.UseLightCache_Experimental = true\n" : "", CompilerFiles(S.Tool, S.Kind == StepKind.Resource));
			return Name;
		}

		// The family of a compiler, and the files a remote worker needs beside it.
		static string CompilerFiles(string Exe, bool IsRc)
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
				var Needed = new Regex(@"^(c1|c1xx|c2|atlprov|tbbmalloc|vcruntime140.*|msvcp140.*|msobj140|mspdb140|mspdbcore|mspft140|mspdbst|cfgpersist|vcmeta|msvcdis140)\.dll$", RegexOptions.IgnoreCase);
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
				S.Append(string.Join(",\n", Extra.Select(f => "\t\t'" + Escape(f) + "'")));
				S.Append("\n\t}\n");
			}
			return S.ToString();
		}

		// The directories in INCLUDE again, where FASTBuild sees them. The compiler looks there last too.
		string AllOptions(Step S)
		{
			if (!Light(S)) return Options(S);
			var Dirs = S.Environment.Where(e => e.StartsWith("INCLUDE=", StringComparison.OrdinalIgnoreCase)).SelectMany(e => e.Substring(8).Split(';')).Where(d => d.Length > 0);
			return Options(S) + string.Concat(Dirs.Select(d => " " + Quote("/I" + d)));
		}

		// A worker compiles preprocessed text, whose name doesn't tell the language.
		static string Options(Step S)
		{
			string Result = string.Join(" ", S.Options.Select(Quote));
			if (S.Kind == StepKind.Resource || S.Options.Any(o => o.Length == 3 && (o.EndsWith("TP") || o.EndsWith("TC")))) return Result;
			return Result + (Path.GetExtension(S.Inputs[0]).ToLowerInvariant() == ".c" ? " /TC" : " /TP");
		}

		public static string Escape(string S)
		{
			return S.Replace("^", "^^").Replace("'", "^'").Replace("$", "^$");
		}

		static string Text(string S)
		{
			// Only the environment can still have others, for instance in a part of PATH nobody needs here.
			return "'" + Escape(string.Concat(S.Select(c => IsAnsi(c) ? c : '?'))) + "'";
		}

		// FASTBuild takes every \" for an escaped quote, also after another backslash.
		static string Quote(string Arg)
		{
			Arg = DriveMap.ToDrive(Arg);
			if (Arg.Length > 0 && Arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return Arg;
			if (Arg.EndsWith("\\")) Arg = Arg.TrimEnd('\\') + "/";
			return "\"" + Arg.Replace("\"", "\\\"") + "\"";
		}
	}
}
