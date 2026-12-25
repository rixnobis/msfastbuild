// fbtrack - stands in for cl.exe, link.exe, lib.exe and rc.exe while MSBuild runs after a FASTBuild.
//
// MSBuild decides what is up to date from tracking files that it writes itself when it runs a tool.
// After a FASTBuild there are none, so it would rebuild everything. msfastbuild starts MSBuild once with
// the tool paths pointing at copies of this program. For every output FASTBuild made and that is newer
// than its inputs, this program only reports what was read and written; MSBuild then writes its own
// tracking files, with its own command lines. For everything else the real tool runs.
//
// MSFB_MANIFEST names the file msfastbuild wrote from `FBuild -showdeps` (see Track.cs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

static class Program
{
	class Obj
	{
		public string Source, Also = "", Call, DepsText;
		// Read only when asked for: MSBuild may start this program once for each of a thousand objects.
		public IEnumerable<string> Deps { get { return DepsText.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(d => Files[int.Parse(d)]); } }
	}

	static readonly StringComparer NoCase = StringComparer.OrdinalIgnoreCase;
	static readonly Dictionary<string, Obj> Objects = new Dictionary<string, Obj>(NoCase);
	static readonly Dictionary<string, string> Outputs = new Dictionary<string, string>(NoCase); // of the linker and the librarian, with the call
	static readonly List<string> Files = new List<string>();
	static readonly Dictionary<string, DateTime> Times = new Dictionary<string, DateTime>(NoCase);

	static int Main()
	{
		string Self = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName);
		string Raw = SkipProgramName(Environment.CommandLine);
		string First = Environment.GetEnvironmentVariable("MSFB_FIRST");
		if (!string.IsNullOrEmpty(First))
			return After(First, Environment.GetEnvironmentVariable("MSFB_TOOL"), Raw);
		LoadManifest(Environment.GetEnvironmentVariable("MSFB_MANIFEST"));
		string Real = OnPath(Self);
		if (Real == null)
		{
			Console.Error.WriteLine("fbtrack : error FBT1: no real " + Self + " on the PATH");
			return 1;
		}
		List<string> Args = Expand(Raw);
		string Calls = Environment.GetEnvironmentVariable("MSFB_CALLS");
		// MSBuild wants to know the order of C++ modules right away, and keeps the answer.
		if (Args.Any(a => IsOption(a, "scanDependencies")))
			return Run(Real, Raw);
		if (!string.IsNullOrEmpty(Calls))
			return WriteDown(Calls, Self, Real, Args);
		ThisCall = CallOf(Self, Real, Args);
		try
		{
			return Pass(Self, Real, Raw, Args);
		}
		catch (Exception E) when (E is IOException || E is UnauthorizedAccessException || E is ArgumentException || E is NotSupportedException)
		{
			Console.WriteLine("  calling the real " + Self + ": " + E.Message);
			return Run(Real, Raw);
		}
	}

	// Called by FASTBuild or ninja: a pre-link event, and then the linker.
	static int After(string First, string Real, string Raw)
	{
		var Info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c \"\"" + First + "\"\"")  
		{
			// A console of its own, as it may change the code page while compilers write to ours, and nobody there to answer a question.
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
		};
		string Env = Environment.GetEnvironmentVariable("MSFB_FIRST_ENV");
		if (File.Exists(Env))
			foreach (string Line in File.ReadAllLines(Env))
			{
				// What is set already comes from MSBuild. Windows has variables that start with an equals sign.
				int At = Line.IndexOf('=', Line.Length > 0 ? 1 : 0);
				if (At > 0 && Line[0] != '=' && !Info.EnvironmentVariables.ContainsKey(Line.Substring(0, At))) Info.EnvironmentVariables[Line.Substring(0, At)] = Line.Substring(At + 1);
			}
		foreach (string Name in new[] { "MSFB_FIRST", "MSFB_FIRST_ENV", "MSFB_TOOL" }) Info.EnvironmentVariables.Remove(Name);
		using (Process P = Process.Start(Info))
		{
			P.StandardInput.Close();
			using (Stream Out = Console.OpenStandardOutput(), Error = Console.OpenStandardError())
			{
				var Errors = P.StandardError.BaseStream.CopyToAsync(Error);
				P.StandardOutput.BaseStream.CopyTo(Out);
				Errors.Wait();
			}
			P.WaitForExit();
			if (P.ExitCode != 0)
			{
				Console.WriteLine("The pre-link event " + First + " ended with " + P.ExitCode + ".");
				return P.ExitCode;
			}
		}
		int Result = Run(Real, Raw);
		if (Result == 0) File.WriteAllText(First + ".done", "");
		return Result;
	}

	static int Pass(string Self, string Real, string Raw, List<string> Args)
	{
		switch (Path.GetFileNameWithoutExtension(Self).ToLowerInvariant())
		{
			case "cl": case "clang-cl": return Compile(Self, Real, Raw, Args);
			case "rc": case "llvm-rc": return Resource(Real, Raw, Args);
			default: return Link(Self, Real, Raw, Args);
		}
	}

	// MSBuild puts the directory of the real tool on the PATH, so a solution can mix toolsets.
	static string OnPath(string Self)
	{
		string Here = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
		return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(d => d.Trim().Trim('"')).Where(d => d.Length > 0 && !NoCase.Equals(d.TrimEnd('\\'), Here))
			.Select(d => Path.Combine(d, Self)).FirstOrDefault(File.Exists);
	}

	// First pass of msfastbuild -x: only the call matters. Names sort in the order of the calls.
	static int WriteDown(string Dir, string Self, string Real, List<string> Args)
	{
		var Lines = new List<string> { "tool\t" + Self, "real\t" + Real, "cwd\t" + Environment.CurrentDirectory };
		foreach (string Name in new[] { "INCLUDE", "EXTERNAL_INCLUDE", "LIB", "LIBPATH", "PATH", "CL", "_CL_", "LINK", "_LINK_", "TMP", "TEMP", "SystemRoot" }.Concat(ForAnalysis(Args)))
		{
			string Value = Environment.GetEnvironmentVariable(Name);
			if (!string.IsNullOrEmpty(Value)) Lines.Add("env\t" + Name + "=" + Value);
		}
		Lines.Add("call\t" + CallOf(Self, Real, Args));
		Lines.AddRange(Args.Select(a => "arg\t" + a));
		File.WriteAllLines(Path.Combine(Dir, DateTime.UtcNow.Ticks + "-" + Process.GetCurrentProcess().Id + ".rec"), Lines);
		return 0;
	}

	// What /analyze is told by variables: the checks beside its own, and directories to leave alone.
	static IEnumerable<string> ForAnalysis(List<string> Args)
	{
		if (!Args.Any(a => a.Length > 1 && string.CompareOrdinal(a, 1, "analyze", 0, 7) == 0)) return new string[0];
		return Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(n => n.StartsWith("Esp", StringComparison.OrdinalIgnoreCase) || NoCase.Equals(n, "CAExcludePath") || NoCase.Equals(n, "CAEmitSarifLog")).OrderBy(n => n, StringComparer.Ordinal);
	}

	static string ThisCall;

	// Stands for everything but the source files that decides what comes out. A file FASTBuild made is only good if MSBuild
	// would make it with the same call now.
	static string CallOf(string Self, string Real, List<string> Args)
	{
		string Tool = Path.GetFileNameWithoutExtension(Self).ToLowerInvariant();
		bool Compiler = Tool == "cl" || Tool == "clang-cl";
		var Parts = new List<string> { Real };
		Parts.AddRange(Compiler ? Args.Take(FirstSource(Args)) : Args);
		foreach (string Name in Compiler ? new[] { "INCLUDE", "EXTERNAL_INCLUDE", "LIBPATH", "CL", "_CL_" }.Concat(ForAnalysis(Args)) : new[] { "LIB", "LINK", "_LINK_" })
			Parts.Add(Name + "=" + Environment.GetEnvironmentVariable(Name));
		using (var Hash = System.Security.Cryptography.SHA256.Create())
			return BitConverter.ToString(Hash.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", Parts))), 0, 12).Replace("-", "");
	}

	// MSBuild puts the sources last.
	static int FirstSource(List<string> Args)
	{
		int First = Args.Count;
		while (First > 0 && Args[First - 1].Length > 0 && Args[First - 1][0] != '/' && Args[First - 1][0] != '-' && Path.HasExtension(Args[First - 1]))
			First--;
		return First;
	}

	// What msfastbuild wrote down is out of date, so it has to ask again the next time.
	static string OtherCall()
	{
		string Manifest = Environment.GetEnvironmentVariable("MSFB_MANIFEST"), End = ".track.txt";
		try { File.Delete(Manifest.Substring(0, Manifest.Length - End.Length) + ".calls\\inputs.txt"); }
		catch (Exception E) when (E is IOException || E is UnauthorizedAccessException) { }
		return "FASTBuild made it with other options";
	}

	// Where tracker.exe, which starts the tools for MSBuild, was told to put its files.
	static readonly string TrackingDir = Environment.GetEnvironmentVariable("TRACKER_INTERMEDIATE") ?? "";

	static void LoadManifest(string Name)
	{
		if (string.IsNullOrEmpty(Name) || !File.Exists(Name)) return;
		foreach (string Line in File.ReadLines(Name))
		{
			string[] P = Line.Split('\t');
			if (P[0] == "F") Files.Add(P[1]);
			else if (P[0] == "O") Outputs[P[1]] = P[2];
			else if (P[0] == "C") Objects[P[1]] = new Obj { Source = P[2], Also = P[4], Call = P[5], DepsText = P[3] };
		}
	}

	// The write time of a file, or MaxValue when it does not exist: a missing input is never up to date.
	static DateTime TimeOf(string Name)
	{
		DateTime T;
		if (!Times.TryGetValue(Name, out T))
			Times[Name] = T = File.Exists(Name) ? File.GetLastWriteTimeUtc(Name) : DateTime.MaxValue;
		return T;
	}

	// Why the output cannot be taken as it is, or null when it can.
	static string Stale(string Output, IEnumerable<string> Inputs)
	{
		DateTime Built = TimeOf(Output);
		if (Built == DateTime.MaxValue) return "it does not exist";
		string Late = Inputs.FirstOrDefault(i => TimeOf(i) > Built);
		return Late == null ? null : File.Exists(Late) ? Late + " is newer" : Late + " is missing";
	}

	static void Explain(string Output, string Why)
	{
		Console.WriteLine("  building " + Output + ": " + Why);
	}

	// What the compiler was told to write apart from the object.
	static IEnumerable<string> Beside(IEnumerable<string> Args, string Source, string Object)
	{
		string[] A = Args.ToArray();
		var Kinds = new[] { new[] { "Fa", ".asm", ".cod" }, new[] { "FR", ".sbr" }, new[] { "Fr", ".sbr" }, new[] { "doc", ".xdc" }, new[] { "sourceDependencies", Path.GetExtension(Source) + ".json" }, new[] { "analyze:log", ".nativecodeanalysis.xml", ".nativecodeanalysis.sarif" } };
		if (A.Any(a => a.Length > 1 && string.CompareOrdinal(a, 1, "analyze", 0, 7) == 0))
			yield return Path.ChangeExtension(Object, ".nativecodeanalysis.xml");
		for (int I = 0; I < A.Length; I++)
			foreach (var Kind in Kinds)
			{
				if (A[I].Length < 2 || (A[I][0] != '/' && A[I][0] != '-') || string.CompareOrdinal(A[I], 1, Kind[0], 0, Kind[0].Length) != 0) continue;
				string Name = A[I].Substring(1 + Kind[0].Length).TrimStart(':').Trim('"');
				if (Name.Length == 0 && Kind[0][0] != 'F' && I + 1 < A.Length) Name = A[I + 1].Trim('"');
				if (Name.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || Name.LastIndexOf(':') > 1 || Name.StartsWith("includesuppressed") || Name.StartsWith("compilerwarnings")) continue;
				if (Name.Length > 0 && !Name.EndsWith("\\") && !Name.EndsWith("/") && !Directory.Exists(Name)) yield return Path.GetFullPath(Name);
				else
					foreach (string Extension in Kind.Skip(1))
						yield return Path.GetFullPath(Path.Combine(Name, Path.GetFileNameWithoutExtension(Source) + Extension));
			}
	}

	static int Compile(string Self, string Real, string Raw, List<string> Args)
	{
		int First = FirstSource(Args);
		string Fo = Args.Take(First).LastOrDefault(a => IsOption(a, "Fo")) ?? "/Fo.\\";
		Fo = Fo.Substring(3).TrimStart(':').Trim('"');

		var Done = new List<KeyValuePair<string, string>>();
		var Left = new List<string>();
		foreach (string Arg in Args.Skip(First))
		{
			string Source = Path.GetFullPath(Arg);
			string Output = Path.GetFullPath(Fo.EndsWith("\\") || Fo.EndsWith("/") ? Fo + Path.GetFileNameWithoutExtension(Source) + ".obj" : Fo);
			Obj O;
			string Why = !Objects.TryGetValue(Output, out O) ? "not made by FASTBuild"
				: !NoCase.Equals(O.Source, Source) ? "FASTBuild made it from " + O.Source
				: O.Call != ThisCall ? OtherCall()
				: Stale(Output, O.Deps.Concat(new[] { Source }));
			if (Why == null)
				Done.Add(new KeyValuePair<string, string>(Source, Output));
			else
			{
				Explain(Output, Why);
				Left.Add(Arg);
			}
		}
		if (Done.Count == 0)
			return Run(Real, Raw);

		int Result = 0;
		if (Left.Count > 0)
		{
			string Rsp = Path.GetTempFileName();
			File.WriteAllText(Rsp, string.Join(" ", Args.Take(First).Concat(Left).Select(Quote)), Encoding.Unicode);
			Result = Run(Real, "@\"" + Rsp + "\"");
			File.Delete(Rsp);
		}

		// cl's own tracking also lists the .pdb of /Fd and the .idb beside it, and Visual Studio's Clean deletes what is listed.
		string Fd = Args.Take(First).LastOrDefault(a => IsOption(a, "Fd"));
		Fd = Fd == null ? "" : Fd.Substring(3).TrimStart(':').Trim('"');
		string Debug = "";
		if (Fd.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
			foreach (string F in new[] { Path.GetFullPath(Fd), Path.ChangeExtension(Path.GetFullPath(Fd), ".idb") })
				if (File.Exists(F)) Debug += F.ToUpperInvariant() + "\r\n";

		// One entry per source.
		StopTracking();
		StringBuilder Reads = new StringBuilder(), Writes = new StringBuilder();
		foreach (var D in Done)
		{
			string Root = "^" + D.Key.ToUpperInvariant() + "\r\n";
			Reads.Append(Root);
			foreach (string Dep in Objects[D.Value].Deps)
			{
				Reads.Append(Dep.ToUpperInvariant()).Append("\r\n");
				if (Dep.EndsWith(".pch", StringComparison.OrdinalIgnoreCase) && File.Exists(Dep + "ast")) Reads.Append(Dep.ToUpperInvariant()).Append("AST\r\n");
			}
			Writes.Append(Root).Append(D.Value.ToUpperInvariant()).Append("\r\n");
			if (Objects[D.Value].Also.Length > 0)
			{
				string Pch = Objects[D.Value].Also;
				Writes.Append(Pch.ToUpperInvariant()).Append("\r\n");
				if (File.Exists(Pch + "ast")) Writes.Append(Pch.ToUpperInvariant()).Append("AST\r\n"); // With /analyze.
			}
			Writes.Append(Debug);
			foreach (string F in Beside(Args.Take(First), D.Key, D.Value).Where(File.Exists)) Writes.Append(F.ToUpperInvariant()).Append("\r\n");
		}
		WriteTracking(Self, Reads.ToString(), Writes.ToString());
		return Result;
	}

	// FASTBuild does not know what a .rc file includes, so the real compiler always runs. When it writes
	// the same bytes the old time is put back, or everything linked with the .res would look out of date.
	static int Resource(string Real, string Raw, List<string> Args)
	{
		string Fo = Args.LastOrDefault(a => IsOption(a, "fo"));
		string Output = Fo == null ? null : Path.GetFullPath(Fo.Substring(3).Trim('"'));
		if (Output == null || !File.Exists(Output))
			return Run(Real, Raw);
		byte[] Before = File.ReadAllBytes(Output);
		DateTime Time = File.GetLastWriteTimeUtc(Output);
		int Result = Run(Real, Raw);
		// Unless something it reads is newer, for then Visual Studio would find it out of date.
		bool Newer = Directory.Exists(TrackingDir) && Directory.GetFiles(TrackingDir, "*." + Child + "*.read.*.tlog").SelectMany(File.ReadLines)
			.Where(l => l.Length > 0 && l[0] != '^').Any(l => File.Exists(l) && File.GetLastWriteTimeUtc(l) > Time);
		if (Result == 0 && !Newer && File.Exists(Output) && File.ReadAllBytes(Output).SequenceEqual(Before))
			File.SetLastWriteTimeUtc(Output, Time);
		return Result;
	}

	// Link and Lib: one output, one entry, under the root the tracker was given.
	static int Link(string Self, string Real, string Raw, List<string> Args)
	{
		string Out = Args.LastOrDefault(a => IsOption(a, "OUT:"));
		if (Out == null)
			return Run(Real, Raw);
		if (Args.Any(a => NoCase.Equals(a.TrimStart('/', '-'), "WINMD:ONLY")))
			return Run(Real, Raw); // Doesn't make what /OUT says.
		string Output = Path.GetFullPath(Out.Substring(5).Trim('"'));
		string[] LibDirs = Args.Where(a => IsOption(a, "LIBPATH:")).Select(a => a.Substring(9).Trim('"'))
			.Concat((Environment.GetEnvironmentVariable("LIB") ?? "").Split(';').Select(d => d.Trim().Trim('"'))).Where(d => d.Length > 0).ToArray();
		var Inputs = new List<string>();
		foreach (string Arg in Args)
		{
			string Name = Arg;
			if (IsOption(Arg, "DEF:")) Name = Arg.Substring(5).Trim('"');
			else if (IsOption(Arg, "MANIFESTINPUT:")) Name = Arg.Substring(15).Trim('"');
			else if (IsOption(Arg, "WHOLEARCHIVE:")) Name = Arg.Substring(14).Trim('"');
			else if (IsOption(Arg, "DEFAULTLIB:")) Name = Arg.Substring(12).Trim('"');
			else if (IsOption(Arg, "ORDER:@")) Name = Arg.Substring(8).Trim('"');
			else if (IsOption(Arg, "DEFARM64NATIVE:")) Name = Arg.Substring(16).Trim('"');
			else if (IsOption(Arg, "KEYFILE:")) Name = Arg.Substring(9).Trim('"');
			else if (IsOption(Arg, "ASSEMBLYRESOURCE:")) Name = Arg.Substring(18).Split(',')[0].Trim('"');
			else if (IsOption(Arg, "ASSEMBLYMODULE:")) Name = Arg.Substring(16).Trim('"');
			else if (IsOption(Arg, "SOURCELINK:")) Name = Arg.Substring(12).Trim('"');
			else if (IsOption(Arg, "NATVIS:")) Name = Arg.Substring(8).Trim('"');
			else if (IsOption(Arg, "STUB:")) Name = Arg.Substring(6).Trim('"');
			else if (Arg.Length == 0 || Arg[0] == '/' || Arg[0] == '-') continue;
			else if (Arg.IndexOfAny(new[] { '*', '?' }) >= 0)
			{
				int At = Arg.LastIndexOfAny(new[] { '\\', '/' }) + 1;
				string Dir = Path.Combine(Environment.CurrentDirectory, Arg.Substring(0, At));
				if (Directory.Exists(Dir)) Inputs.AddRange(Directory.GetFiles(Dir, Arg.Substring(At)).Select(Path.GetFullPath));
				continue;
			}
			string Found = new[] { Name }.Concat(LibDirs.Select(d => Path.Combine(d, Name))).FirstOrDefault(File.Exists);
			if (Found != null || Name == Arg) Inputs.Add(Path.GetFullPath(Found ?? Name));
		}
		// Sources can name libraries too: #pragma comment(lib, "x.lib"). So can what is in those libraries.
		bool Links = !Path.GetFileNameWithoutExtension(Self).ToLowerInvariant().Contains("lib");
		if (Links && !Args.Any(a => NoCase.Equals(a.TrimStart('/', '-'), "NODEFAULTLIB")))
		{
			var Known = new HashSet<string>(Args.Where(a => IsOption(a, "NODEFAULTLIB:")).Select(a => a.Substring(14).Trim('"')).Select(l => Path.HasExtension(l) ? l : l + ".lib"), NoCase);
			var Read = new HashSet<string>(NoCase);
			for (int I = 0; I < Inputs.Count; I++)
				if (Read.Add(Inputs[I]) && File.Exists(Inputs[I]))
					foreach (string Name in Directives.Libraries(Inputs[I]).Where(Known.Add))
					{
						string Found = new[] { "" }.Concat(LibDirs).Select(d => Path.Combine(d, Name)).FirstOrDefault(File.Exists);
						if (Found != null) Inputs.Add(Path.GetFullPath(Found));
					}
		}
		// A pattern can match what the linker makes itself.
		string Own = Args.Where(a => IsOption(a, "IMPLIB:")).Select(a => Path.GetFullPath(a.Substring(8).Trim('"'))).LastOrDefault();
		Inputs = Inputs.Where(i => !NoCase.Equals(i, Own) && !NoCase.Equals(i, Output)).Distinct(NoCase).ToList();
		string Call;
		string Why = !Outputs.TryGetValue(Output, out Call) ? "not made by FASTBuild" : Call != ThisCall ? OtherCall() : Stale(Output, Inputs);
		if (Why != null)
		{
			Explain(Output, Why);
			return Run(Real, Raw);
		}
		string Root = TrackingRoot();
		if (Root == null)
			return Run(Real, Raw);
		StopTracking();
		var Written = new List<string> { Output };
		// Visual Studio's Clean deletes what is listed here.
		foreach (string Option in new[] { "PDB:", "IMPLIB:", "MANIFESTFILE:", "MAP:", "PDBSTRIPPED:", "ILK:", "LTCGOUT:" })
			foreach (string File_ in Args.Where(a => IsOption(a, Option)).Select(a => Path.GetFullPath(a.Substring(1 + Option.Length).Trim('"'))))
			{
				Written.Add(File_);
				if (Option == "IMPLIB:") Written.Add(Path.ChangeExtension(File_, ".exp"));
				if (Option == "LTCGOUT:") Written.Add(Path.ChangeExtension(File_, ".ipdb"));
			}
		// One that is older than an input isn't from this link, and MSBuild would link again over it.
		DateTime Newest = Inputs.Select(TimeOf).DefaultIfEmpty(DateTime.MinValue).Max();
		Written.RemoveAll(w => TimeOf(w) == DateTime.MaxValue || TimeOf(w) < Newest);
		Func<IEnumerable<string>, string> Entry = l => Root + "\r\n" + string.Concat(l.Select(f => f.ToUpperInvariant() + "\r\n"));
		WriteTracking(Self, Entry(Inputs), Entry(Written));
		return 0;
	}

	// The name the real tool's file has, or one more file beside it, which the MSBuild task merges.
	static void WriteTracking(string Self, string Reads, string Writes)
	{
		if (TrackingDir.Length == 0) return; // The project wants no tracking.
		Directory.CreateDirectory(TrackingDir);
		string Tool = Path.Combine(TrackingDir, Path.GetFileNameWithoutExtension(Self));
		string Extra = Tool + ".fb" + Guid.NewGuid().ToString("N"); // The number of a process soon comes again.
		foreach (var Kind in new[] { new[] { ".read.1.tlog", Reads }, new[] { ".write.1.tlog", Writes } })
		{
			// MSBuild calls clang-cl once for each file, several at a time.
			FileStream File_;
			try { File_ = new FileStream(Tool + Kind[0], FileMode.CreateNew); }
			catch (IOException) { File_ = new FileStream(Extra + Kind[0], FileMode.CreateNew); }
			using (var Log = new StreamWriter(File_, Encoding.Unicode)) Log.Write(Kind[1]);
		}
	}

	// Started by the tracker, the linker leaves no trace of its lnk{...}.tmp (mt.exe writes it); started from here it does, and
	// Visual Studio then finds an output missing on every build.
	static void ForgetTemporaries()
	{
		string Temp = Path.GetTempPath();
		if (Directory.Exists(TrackingDir))
			foreach (string Log in Directory.GetFiles(TrackingDir, "*." + Child + "*.tlog"))
			{
				string[] Lines = File.ReadAllLines(Log);
				string[] Kept = Lines.Where(l =>
				{
					string Name = l.StartsWith(@"\\?\") ? l.Substring(4) : l;
					return !Name.StartsWith(Temp, StringComparison.OrdinalIgnoreCase) || File.Exists(Name);
				}).ToArray();
				if (Kept.Length < Lines.Length)
					File.WriteAllLines(Log, Kept, Encoding.Unicode);
			}
	}

	static bool IsOption(string Arg, string Name)
	{
		return Arg.Length > Name.Length && (Arg[0] == '/' || Arg[0] == '-') && string.Compare(Arg, 1, Name, 0, Name.Length, Name == "Fo" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) == 0;
	}

	static int Child; // The last tool that ran.

	static int Run(string Exe, string Arguments)
	{
		using (Process P = Process.Start(new ProcessStartInfo(Exe, Arguments) { UseShellExecute = false }))
		{
			P.WaitForExit();
			StopTracking(); // The child reports for itself.
			Child = P.Id;
			ForgetTemporaries();
			return P.ExitCode;
		}
	}

	[DllImport("kernel32", CharSet = CharSet.Ansi)]
	static extern IntPtr GetProcAddress(IntPtr Module, string Name);
	delegate int StopFunction();
	[UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
	delegate int WriteFunction(string Dir, string Name);

	// MSBuild starts the tools through tracker.exe, which loads FileTracker into them. It also logs the
	// .NET runtime and the manifest, neither of which the real tool would read, so its log is not used.
	static T Tracker<T>(string Name) where T : class
	{
		foreach (ProcessModule M in Process.GetCurrentProcess().Modules)
			if (M.ModuleName.StartsWith("FileTracker", StringComparison.OrdinalIgnoreCase))
			{
				IntPtr F = GetProcAddress(M.BaseAddress, Name);
				if (F != IntPtr.Zero)
					return Marshal.GetDelegateForFunctionPointer(F, typeof(T)) as T;
			}
		return null;
	}

	static void StopTracking()
	{
		var Stop = Tracker<StopFunction>("StopTrackingAndCleanup");
		if (Stop != null) Stop();
	}

	// The root line ("^A.OBJ|B.OBJ") only the tracker knows, so it is asked to write its log once.
	static string TrackingRoot()
	{
		var Write = Tracker<WriteFunction>("WriteContextTLogs");
		if (Write == null) return null;
		string Dir = Path.Combine(Path.GetTempPath(), "fbtrack" + Process.GetCurrentProcess().Id);
		Directory.CreateDirectory(Dir);
		try
		{
			Write(Dir, "root");
			return Directory.GetFiles(Dir).SelectMany(File.ReadLines).FirstOrDefault(l => l.StartsWith("^"));
		}
		finally
		{
			Directory.Delete(Dir, true);
		}
	}

	static List<string> Expand(string Raw)
	{
		var Args = new List<string>();
		foreach (string Arg in Split(Raw))
		{
			if (Arg.StartsWith("@"))
				foreach (string Line in File.ReadAllLines(Arg.Substring(1).Trim('"')))
					Args.AddRange(Split(Line));
			else
				Args.Add(Arg);
		}
		return Args;
	}

	static string Quote(string Arg)
	{
		if (Arg.Length > 0 && Arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return Arg;
		StringBuilder S = new StringBuilder("\"");
		int Slashes = 0;
		foreach (char C in Arg)
		{
			if (C == '\\') { Slashes++; continue; }
			S.Append('\\', C == '"' ? 2 * Slashes + 1 : Slashes).Append(C);
			Slashes = 0;
		}
		return S.Append('\\', 2 * Slashes).Append('"').ToString();
	}

	static string SkipProgramName(string S)
	{
		int I = 0;
		if (S.StartsWith("\"")) I = S.IndexOf('"', 1) + 1;
		else while (I < S.Length && !char.IsWhiteSpace(S[I])) I++;
		return S.Substring(I).TrimStart();
	}

	// The C runtime's rules: 2n backslashes and a quote are n backslashes, 2n+1 are n and a literal quote.
	static IEnumerable<string> Split(string S)
	{
		int I = 0;
		while (true)
		{
			while (I < S.Length && char.IsWhiteSpace(S[I])) I++;
			if (I >= S.Length) yield break;
			StringBuilder A = new StringBuilder();
			bool Quoted = false;
			while (I < S.Length && (Quoted || !char.IsWhiteSpace(S[I])))
			{
				int Slashes = 0;
				while (I < S.Length && S[I] == '\\') { Slashes++; I++; }
				if (I < S.Length && S[I] == '"')
				{
					A.Append('\\', Slashes / 2);
					if (Slashes % 2 == 1) A.Append('"');
					else Quoted = !Quoted;
					I++;
				}
				else
				{
					A.Append('\\', Slashes);
					if (Slashes == 0) A.Append(S[I++]);
				}
			}
			yield return A.ToString();
		}
	}
}
