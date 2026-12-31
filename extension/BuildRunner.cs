// BuildRunner.cs - runs msfastbuild.exe, passes on what it prints, and stops it with everything it started.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace msfastbuild.Extension
{
	public sealed class BuildRequest
	{
		public string Solution, Project = "", Configuration, Platform;
		public string VisualStudio = ""; // Its directory.
		public string FBuild;
		public string FBuildArguments = "";
		public bool Z7, LightCache;
		public Dictionary<string, string> Environment = new Dictionary<string, string>();

		// Beside Visual Studio's own files about the solution. FASTBuild keeps what it knows next to it.
		public string BuildFile
		{
			get
			{
				string Name = Path.GetFileNameWithoutExtension(Solution) + "-" + Configuration + "-" + Platform;
				return Path.Combine(Path.GetDirectoryName(Solution), ".vs", "msfastbuild", Regex.Replace(Name, @"[^\w.-]", "_"), "build.bff");
			}
		}

		public string Arguments(string EventName)
		{
			var A = new List<string> { "-s", Solution, "-c", Configuration, "-f", Platform, "-o", BuildFile, "-b", FBuild, "--host", EventName };
			if (Project.Length > 0) { A.Add("-p"); A.Add(Project); }
			if (VisualStudio.Length > 0) { A.Add("-v"); A.Add(VisualStudio.TrimEnd('\\')); }
			if (Z7) A.Add("-z");
			if (LightCache) A.Add("--light-cache");
			// In one piece, as it starts with a dash.
			A.Add("-a" + ("-monitor -noprogress " + FBuildArguments).Trim());
			return string.Join(" ", A.ConvertAll(Quote));
		}

		static string Quote(string S)
		{
			if (S.Length > 0 && S.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return S;
			var B = new StringBuilder("\"");
			int Slashes = 0;
			foreach (char C in S)
			{
				if (C == '\\') { Slashes++; continue; }
				B.Append('\\', C == '"' ? 2 * Slashes + 1 : Slashes).Append(C);
				Slashes = 0;
			}
			return B.Append('\\', 2 * Slashes).Append('"').ToString();
		}
	}

	public sealed class BuildRunner
	{
		public const int CancelledExitCode = 3;
		static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

		public static readonly string Temp = Path.Combine(Path.GetTempPath(), "msfastbuild", Process.GetCurrentProcess().Id.ToString());

		readonly object Lock = new object();
		EventWaitHandle Stop;
		CancellationTokenSource Kill;
		KillJob Current;

		// The exit code of msfastbuild. Line is called from other threads.
		public async Task<int> RunAsync(string Tool, BuildRequest R, Action<string> Line)
		{
			string EventName = "msfastbuild-" + Guid.NewGuid().ToString("N");
			Directory.CreateDirectory(Path.GetDirectoryName(R.BuildFile));
			using (var Stop_ = new EventWaitHandle(false, EventResetMode.ManualReset, EventName))
			using (var Kill_ = new CancellationTokenSource())
			using (var Job = new KillJob())
			using (var P = new Process())
			{
				lock (Lock) { Stop = Stop_; Kill = Kill_; Current = Job; }
				try
				{
					P.StartInfo = new ProcessStartInfo(Tool, R.Arguments(EventName))
					{
						UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
						StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(R.Solution)
					};
					// FBuild writes its log for the window there. With one place for all, two Visual Studios would show the same build.
					RemoveOldTemp();
					Directory.CreateDirectory(Temp);
					P.StartInfo.EnvironmentVariables["FASTBUILD_TEMP_PATH"] = Temp;
					foreach (var E in R.Environment) P.StartInfo.EnvironmentVariables[E.Key] = E.Value;
					var Exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					P.EnableRaisingEvents = true;
					P.Exited += (S, E) => Exited.TrySetResult(true);
					int Open = 2;
					var AllRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					DataReceivedEventHandler Read = (S, E) =>
					{
						if (E.Data != null) Line(E.Data);
						else if (Interlocked.Decrement(ref Open) == 0) AllRead.TrySetResult(true);
					};
					P.OutputDataReceived += Read;
					P.ErrorDataReceived += Read;
					P.Start();
					Job.Add(P);
					P.BeginOutputReadLine();
					P.BeginErrorReadLine();
					using (Kill_.Token.Register(Job.Kill))
						await Exited.Task.ConfigureAwait(false);
					// mspdbsrv.exe outlives the compiler and can keep the pipe open.
					await Task.WhenAny(AllRead.Task, Task.Delay(2000)).ConfigureAwait(false);
					if (!Kill_.IsCancellationRequested) Job.Release();
					return Kill_.IsCancellationRequested ? CancelledExitCode : P.ExitCode;
				}
				finally
				{
					lock (Lock) { Stop = null; Kill = null; Current = null; }
				}
			}
		}

		static void RemoveOldTemp()
		{
			string All = Path.GetDirectoryName(Temp);
			if (!Directory.Exists(All)) return;
			foreach (string Dir in Directory.GetDirectories(All))
				try
				{
					int Id;
					if (!int.TryParse(Path.GetFileName(Dir), out Id)) continue;
					try { Process.GetProcessById(Id).Dispose(); }
					catch (ArgumentException) { Directory.Delete(Dir, true); }
				}
				catch (Exception E) when (E is IOException || E is UnauthorizedAccessException) { }
		}

		// Asks first, so nobody leaves half a file. What is still there after a while is killed.
		public bool Cancel()
		{
			lock (Lock)
			{
				if (Stop == null) return false;
				Stop.Set();
				Kill.CancelAfter(Patience);
				return true;
			}
		}

		// For the end of Visual Studio: msfastbuild was asked to stop and cleans up, so it isn't killed.
		public void LetGo()
		{
			lock (Lock)
			{
				if (Stop == null) return;
				Stop.Set();
				Current.Release();
			}
		}

		// A Windows job object: its processes end with this one, whatever happens to it.
		sealed class KillJob : IDisposable
		{
			[StructLayout(LayoutKind.Sequential)]
			struct Limits
			{
				public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
				public uint LimitFlags;
				public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
				public uint ActiveProcessLimit;
				public UIntPtr Affinity;
				public uint PriorityClass, SchedulingClass;
				public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
				public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
			}

			[DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr Security, string Name);
			[DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr Job, int Class, ref Limits Info, int Length);
			[DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr Job, IntPtr Process);
			[DllImport("kernel32.dll")] static extern bool TerminateJobObject(IntPtr Job, uint ExitCode);
			[DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr Handle);

			const uint KillOnClose = 0x2000;
			const int ExtendedLimitInformation = 9;
			readonly IntPtr Handle = CreateJobObject(IntPtr.Zero, null);

			public KillJob() { Set(KillOnClose); }

			void Set(uint Flags)
			{
				var L = new Limits { LimitFlags = Flags };
				SetInformationJobObject(Handle, ExtendedLimitInformation, ref L, Marshal.SizeOf(typeof(Limits)));
			}

			public void Add(Process P) { AssignProcessToJobObject(Handle, P.Handle); }
			public void Kill() { TerminateJobObject(Handle, CancelledExitCode); }
			// mspdbsrv.exe may serve somebody else by now.
			public void Release() { Set(0); }
			public void Dispose() { CloseHandle(Handle); }
		}
	}

	// What msfastbuild says about a machine on which nothing compiles.
	public static class BrokenMachine
	{
		static readonly Regex Form = new Regex(@"^Machine (\S+) (failed|was right|was left out)\b");

		// The text for the window: null when the line is about something else, and empty when the machine is not to blame.
		public static string Parse(string Line)
		{
			Match M = Form.Match(Line);
			return !M.Success ? null : M.Groups[2].Value == "was right" ? "" : M.Groups[2].Value == "failed" ? Line : null;
		}
	}

	// What msfastbuild says when it asked for other machines and none is there.
	public static class NoMachine
	{
		public static string Parse(string Line)
		{
			return Line.StartsWith("No other machine helps: ", StringComparison.Ordinal) ? Line : null;
		}
	}

	// An error or a warning in the form the compiler, the linker and MSBuild print them.
	public sealed class Diagnostic
	{
		public string File, Code, Text, Project;
		public int Line, Column;
		public bool IsError;

		static readonly Regex Form = new Regex(@"^\s*(?:\d+>)?(?:(?<file>.+?)\((?<line>\d+)(?:,(?<column>\d+))?[\d,-]*\)|(?<file>(?:[A-Za-z]:)?[^:]*?[^: ]))\s*:\s+(?:fatal )?(?<kind>error|warning)\s+(?<code>[A-Z]+\d+)\s*:\s*(?<text>.*?)(?:\s+\[(?<project>[^\[\]]+proj)\])?\s*$", RegexOptions.CultureInvariant);

		public static Diagnostic Parse(string S)
		{
			if (S.IndexOf("error", StringComparison.Ordinal) < 0 && S.IndexOf("warning", StringComparison.Ordinal) < 0) return null;
			Match M = Form.Match(S);
			if (!M.Success) return null;
			int Line, Column;
			int.TryParse(M.Groups["line"].Value, out Line);
			int.TryParse(M.Groups["column"].Value, out Column);
			return new Diagnostic
			{
				File = M.Groups["file"].Value, Line = Line, Column = Column, IsError = M.Groups["kind"].Value == "error",
				Code = M.Groups["code"].Value, Text = M.Groups["text"].Value, Project = M.Groups["project"].Value
			};
		}

		// FASTBuild and MSBuild may both report it, MSBuild with the project.
		public string Key { get { return (File + "|" + Line + "|" + Code + "|" + Text).ToLowerInvariant(); } }
	}
}
