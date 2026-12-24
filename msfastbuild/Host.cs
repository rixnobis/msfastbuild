// Host.cs - for a program that runs msfastbuild, like the Visual Studio extension: output in UTF-8, and a way to stop a build.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace msfastbuild
{
	public static class Host
	{
		public const int CancelledExitCode = 3;
		public static volatile bool Cancelled;
		static DateTime CancelledAt;

		[DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr Handler, bool Add);
		[DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint Event, uint Group);

		[DllImport("kernel32.dll")] static extern uint GetConsoleOutputCP();
		[DllImport("kernel32.dll")] static extern bool SetConsoleOutputCP(uint CodePage);

		// The compiler prints names of files in the code page of the console, and FASTBuild and ninja read them there. This runs one
		// of them with the code page it expects. Without a Line, it prints for itself.
		public static int Run(ProcessStartInfo Info, Encoding Names, Action<string> Line)
		{
			Info.UseShellExecute = false;
			if (Line != null)
			{
				Info.RedirectStandardOutput = true;
				Info.StandardOutputEncoding = Names;
			}
			uint Before = GetConsoleOutputCP();
			Encoding Own = Console.OutputEncoding;
			// On a console, what is printed here has to change with it. Whoever reads a pipe expects no change.
			if (Console.IsOutputRedirected) SetConsoleOutputCP((uint)Names.CodePage);
			else Console.OutputEncoding = Names;
			try
			{
				using (Process P = Process.Start(Info))
				{
					string Text;
					while (Line != null && (Text = P.StandardOutput.ReadLine()) != null) Line(Text);
					Wait(P);
					return P.ExitCode;
				}
			}
			finally
			{
				if (!Console.IsOutputRedirected) Console.OutputEncoding = Own;
				else if (Before != 0) SetConsoleOutputCP(Before);
			}
		}

		// Ctrl+C stops the tools, which belong to the same console, and this program cleans up. A host makes a named event and sets it.
		public static void Start(string EventName)
		{
			Console.CancelKeyPress += (Sender, E) => { E.Cancel = true; Cancel(); };
			if (EventName.Length == 0) return;
			Console.OutputEncoding = new UTF8Encoding(false);
			SetConsoleCtrlHandler(IntPtr.Zero, false); // Programs started from here inherit whether Ctrl+C counts.
			EventWaitHandle Stop = EventWaitHandle.OpenExisting(EventName);
			new Thread(() =>
			{
				Stop.WaitOne();
				Asked = true;
				Cancel();
				// Ctrl+C for everything on this console. FBuild, ninja and MSBuild all stop their tools and end by themselves.
				GenerateConsoleCtrlEvent(0, 0);
			}) { IsBackground = true }.Start();
		}

		// A program that was only being started when Ctrl+C came has not heard it, so it is said again.
		public static void Wait(Process P)
		{
			while (!P.WaitForExit(1000))
				if (Cancelled && Asked) GenerateConsoleCtrlEvent(0, 0);
			P.WaitForExit();
		}

		static volatile bool Asked; // By the host. Whoever presses Ctrl+C can do it again.

		static void Cancel()
		{
			CancelledAt = DateTime.UtcNow;
			Cancelled = true;
		}

		// A linker that was stopped leaves a file that is newer than everything it was made from.
		public static void RemoveUnfinished(IEnumerable<Step> Steps, DateTime Start)
		{
			foreach (Step S in Steps)
				foreach (string Name in S.Outputs.Where(File.Exists))
					try
					{
						if (File.GetLastWriteTimeUtc(Name) >= (S.Compiles ? CancelledAt.AddSeconds(-2) : Start)) File.Delete(Name);
					}
					catch (Exception E) when (E is IOException || E is UnauthorizedAccessException)
					{
						Console.WriteLine("Can't remove " + Name + ", which may be incomplete: " + E.Message);
					}
		}
	}
}
