// NinjaWriter.cs - writes a Plan as a build.ninja, and runs it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace msfastbuild
{
	public static class NinjaWriter
	{
		public static void Write(Plan P, string FileName, string Ninja)
		{
			var S = new StringBuilder("ninja_required_version = 1.10\nbuilddir = " + Value(FileName) + ".d\n\n");
			// ninja has no environment for a step of its own. Its msvc tool can load one from a file.
			string Run = "\"" + Value(Ninja) + "\" -t msvc -e $env -- \"$tool\" @$out.rsp\n  rspfile = $out.rsp\n  rspfile_content = $args\n";
			S.Append("rule compile\n  deps = msvc\n  description = $in\n  command = " + Run + "\n");
			S.Append("rule link\n  restat = 1\n  description = $out\n  command = " + Run + "\n");
			// rc takes no response file.
			S.Append("rule resource\n  description = $in\n  command = \"" + Value(Ninja) + "\" -t msvc -e $env -- \"$tool\" $args\n\n");
			// To ninja two spellings are two files.
			var Spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (string O in P.Steps.SelectMany(s => s.Outputs)) Spelling[O] = O;
			Func<string, string> PathOf = s =>
			{
				string First;
				if (!Spelling.TryGetValue(s, out First)) Spelling[s] = First = s;
				return Value(First).Replace(" ", "$ ").Replace(":", "$:");
			};
			var Environments = new Dictionary<string, string>();
			foreach (Step T in P.Steps)
			{
				// ninja only knows what the compiler includes from what it prints, and only in English.
				string Block = string.Concat(T.Environment.Select(e => e + "\0")) + "VSLANG=1033\0\0", Env;
				if (!Environments.TryGetValue(Block, out Env))
				{
					// Named after what is in it, so that a change of environment is a change of command.
					Environments[Block] = Env = FileName + ".env-" + Program.Name(Block);
					File.WriteAllText(Env, Block, new UTF8Encoding(false));
				}
				var Args = new List<string>(); // With a byte order mark in the response file, or the tools take it for ANSI.
				switch (T.Kind)
				{
					case StepKind.Precompile:
					case StepKind.Compile: Args.AddRange(T.Options); Args.Add("/showIncludes"); Args.Add("/Fo" + T.Output); Args.AddRange(T.Inputs); break;
					case StepKind.Resource: Args.AddRange(T.Options); Args.Add("/fo" + T.Output); Args.AddRange(T.Inputs); break;
					default: Args.Add("/OUT:" + T.Output); Args.AddRange(T.Options); Args.AddRange(T.Inputs); Args.AddRange(T.SystemLibraries); break;
				}
				string More = string.Concat(T.Outputs.Skip(1).Select(o => " " + PathOf(o)));
				S.Append("build " + PathOf(T.Output) + (More.Length > 0 ? " |" + More : "") + ": " + (T.Kind == StepKind.Resource ? "resource" : T.Compiles ? "compile" : "link") + string.Concat(T.Inputs.Select(i => " " + PathOf(i))));
				string Unseen = string.Concat((T.Kind == StepKind.Compile && T.Precompiled != null ? new[] { T.Precompiled } : new string[0]).Concat(T.Reads).Select(r => " " + PathOf(r)));
				if (Unseen.Length > 0) S.Append(" |" + Unseen);
				S.Append("\n  tool = " + Value(T.Tool) + "\n  env = \"" + Value(Env) + "\"\n  args = " + (T.Kind != StepKind.Resource && Args.Any(a => a.Any(c => c > 127)) ? "\uFEFF" : "") + Value(string.Join(" ", Args.Select(Quote))) + "\n\n");
			}
			string Text = S.ToString();
			if (!File.Exists(FileName) || File.ReadAllText(FileName) != Text)
				File.WriteAllText(FileName, Text);
		}

		public static int Run(string Ninja, string Arguments, Action<string> Line)
		{
			return Host.Run(new ProcessStartInfo(Ninja, Arguments), new UTF8Encoding(false), Line);
		}

		// Whether the compiler says it in English. Otherwise nothing would be built again after a change in a header.
		public static bool IsUnderstood(Step Compile, string Dir)
		{
			Directory.CreateDirectory(Dir);
			string Source = Path.Combine(Dir, "language.cpp"), Header = Path.Combine(Dir, "language.h");
			File.WriteAllText(Header, "");
			File.WriteAllText(Source, "#include \"language.h\"\n");
			var Info = new ProcessStartInfo(Compile.Tool, "/nologo /c /showIncludes /Zs \"" + Source + "\"") { UseShellExecute = false, RedirectStandardOutput = true };
			Info.EnvironmentVariables["VSLANG"] = "1033";
			using (Process P = Process.Start(Info))
			{
				string Text = P.StandardOutput.ReadToEnd();
				P.WaitForExit();
				return Text.Contains("Note: including file:");
			}
		}

		// What each object was made from, by the compiler's own account.
		public static Dictionary<string, List<string>> Includes(string Ninja, string FileName)
		{
			var Result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
			var Full = new Dictionary<string, string>(); // The same headers come up for nearly every object.
			List<string> Current = null;
			Run(Ninja, "-f \"" + FileName + "\" -t deps", Line =>
			{
				if (Line.StartsWith("    ")) 
				{
					if (Current == null) return;
					string Name = Line.Trim(), Path_;
					if (!Full.TryGetValue(Name, out Path_)) Full[Name] = Path_ = Path.GetFullPath(Name);
					Current.Add(Path_);
					return;
				}
				int At = Line.IndexOf(": #deps");
				Current = At > 0 && Line.EndsWith("(VALID)") ? Result[Path.GetFullPath(Line.Substring(0, At))] = new List<string>() : null;
			});
			return Result;
		}

		static string Value(string S)
		{
			return S.Replace("$", "$$");
		}

		// By the rules of the C runtime, which cl and link follow in response files too.
		static string Quote(string Arg)
		{
			if (Arg.Length > 0 && Arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return Arg;
			var S = new StringBuilder("\"");
			int Slashes = 0;
			foreach (char C in Arg)
			{
				if (C == '\\') { Slashes++; continue; }
				S.Append('\\', C == '"' ? 2 * Slashes + 1 : Slashes).Append(C);
				Slashes = 0;
			}
			return S.Append('\\', 2 * Slashes).Append('"').ToString();
		}
	}
}
