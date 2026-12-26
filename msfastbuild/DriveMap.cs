// DriveMap.cs - builds the checkout under a drive letter (subst), so that every path is the same everywhere.
// FASTBuild's cache key covers the preprocessed text and the command line, and both hold full paths.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace msfastbuild
{
	public static class DriveMap
	{
		static string Drive = ""; // "R:"
		static string Root = "";  // the checkout, no backslash at the end

		[DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
		static extern int QueryDosDevice(string Device, StringBuilder Target, int Size);

		// The mapping stays after the build: the debugger looks for the sources under the drive letter.
		public static void Mount(string Letter, string FileInCheckout)
		{
			Letter = Letter.TrimEnd(':', '\\');
			if (Letter.Length != 1 || !char.IsLetter(Letter[0]))
				throw new ArgumentException("-d wants one drive letter.");
			Drive = Letter.ToUpperInvariant() + ":";
			Root = FindRoot(Path.GetDirectoryName(Path.GetFullPath(FileInCheckout)));

			StringBuilder Target = new StringBuilder(1024);
			if (QueryDosDevice(Drive, Target, Target.Capacity) != 0)
			{
				if (string.Equals(Target.ToString(), @"\??\" + Root, StringComparison.OrdinalIgnoreCase))
					return;
				throw new InvalidOperationException("Drive " + Drive + " is taken by " + Target + ", not by " + Root + ". `subst " + Drive + " /d` frees it if it is an old mapping.");
			}
			using (Process P = Process.Start(new ProcessStartInfo("subst.exe", Drive + " \"" + Root + "\"") { UseShellExecute = false }))
			{
				P.WaitForExit();
				if (P.ExitCode == 0)
					return;
			}
			throw new InvalidOperationException("Could not map " + Drive + " to " + Root + ".");
		}

		static string FindRoot(string Dir)
		{
			for (DirectoryInfo D = new DirectoryInfo(Dir); D != null; D = D.Parent)
				if (Directory.Exists(Path.Combine(D.FullName, ".git")) || File.Exists(Path.Combine(D.FullName, ".git")))
					return D.FullName.TrimEnd('\\');
			return Dir.TrimEnd('\\');
		}

		// An argument gets its drive before its quotes, which a checkout with a space in its name would need and another one wouldn't.
		public static string ToDrive(string Arg)
		{
			if (Drive.Length == 0) return Arg;
			if (Arg.EndsWith(Root, StringComparison.OrdinalIgnoreCase)) Arg += "\\";
			return ToDrive(Arg, S => S);
		}

		public static string ToDrive(string Bff, Func<string, string> Escape)
		{
			if (Drive.Length == 0) return Bff;
			string From = Escape(Root);
			foreach (char Slash in new[] { '\\', '/' })
				Bff = Replace(Bff, From.Replace('\\', Slash) + Slash, Drive + Slash);
			return Bff;
		}

		public static string FromDrive(string Name)
		{
			return Drive.Length > 0 && Name.StartsWith(Drive + "\\", StringComparison.OrdinalIgnoreCase) ? Root + Name.Substring(2) : Name;
		}

		static string Replace(string Text, string From, string To)
		{
			StringBuilder S = new StringBuilder();
			int Last = 0, I;
			while ((I = Text.IndexOf(From, Last, StringComparison.OrdinalIgnoreCase)) >= 0)
			{
				S.Append(Text, Last, I - Last).Append(To);
				Last = I + From.Length;
			}
			return S.Append(Text, Last, Text.Length - Last).ToString();
		}
	}
}
