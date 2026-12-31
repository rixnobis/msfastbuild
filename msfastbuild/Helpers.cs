// Helpers.cs - asks the other machines whether they are there. FASTBuild says nothing when none of them is, and builds alone.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace msfastbuild
{
	public sealed class Helpers
	{
		public const string Nobody = "No other machine helps";

		// Of FASTBuild 1.15. A worker hangs up on another version, and each version has its own list in the shared folder.
		public const int KnownProtocol = 22;
		public int Protocol = KnownProtocol; // 0: not known.
		public int Port = 31264;
		// FBuild waits two seconds for a connection. Windows needs as long to say that a machine refuses one.
		public int Patience = 3500, FolderPatience = 8000;

		public string Named = "", Folders = ""; // FASTBUILD_WORKERS and FASTBUILD_BROKERAGE_PATH, each a list with semicolons.
		public Func<string, bool> IsMe = LocalAddress;

		sealed class Helper
		{
			public string Address, Host = "", Wrong;
			public override string ToString() { return Host.Length > 0 && Host != Address ? Host + " (" + Address + ")" : Address; }
		}

		// Prints what it finds while the build goes on. Whoever ends has to wait for it.
		public static Task Start(string FBuild, Action<string> Line)
		{
			return Task.Run(() =>
			{
				try
				{
					var H = new Helpers
					{
						Protocol = ProtocolOf(FBuild), Named = Environment.GetEnvironmentVariable("FASTBUILD_WORKERS") ?? "",
						Folders = Environment.GetEnvironmentVariable("FASTBUILD_BROKERAGE_PATH") ?? ""
					};
					Line(H.Report());
				}
				catch (Exception E) { Line("The other machines could not be asked whether they are there: " + E.Message); }
			});
		}

		static int ProtocolOf(string FBuild)
		{
			try
			{
				using (Process P = Process.Start(new ProcessStartInfo(FBuild, "-version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
					return Regex.IsMatch(P.StandardOutput.ReadToEnd(), @"\bv1\.15\b") ? KnownProtocol : 0;
			}
			catch (System.ComponentModel.Win32Exception) { return 0; }
		}

		public string Report()
		{
			// The order in which FBuild looks: the folder counts only when no machine is named.
			List<Helper> All = Split(Named).Select(a => new Helper { Address = a }).ToList();
			bool ByName = All.Count > 0;
			string[] Roots = Split(Folders);
			string Problem = "";
			List<Helper> There = Roots.Length == 0 ? new List<Helper>() : ReadFolders(Roots, out Problem);
			if (ByName)
				foreach (Helper H in All) H.Host = There.Where(t => t.Address == H.Address).Select(t => t.Host).FirstOrDefault() ?? "";
			else
			{
				if (Roots.Length == 0) return Nobody + ": no shared folder is set, and the environment variable FASTBUILD_WORKERS names none.";
				All = There.Where(h => !IsMe(h.Address)).ToList();
				if (All.Count == 0)
					return Nobody + ": " + (Problem.Length > 0 ? Problem : There.Count > 0 ? "only this one is listed in " + string.Join(";", Roots) : "none is listed in " + string.Join(";", Roots)) + ".";
			}

			Task.WaitAll(All.Select(h => Task.Factory.StartNew(() => h.Wrong = Ask(h.Address), TaskCreationOptions.LongRunning)).ToArray());
			List<Helper> Good = All.Where(h => h.Wrong == null).ToList(), Bad = All.Except(Good).ToList();
			string From = Bad.Count == 0 ? "" : " Listed in " + (ByName ? "the environment variable FASTBUILD_WORKERS" : string.Join(";", Roots)) + ".";
			if (ByName && Roots.Length > 0) From = " FASTBuild asks only the machines in the environment variable FASTBUILD_WORKERS while that is set, and not those in the shared folder.";
			string Wrong = string.Join(", ", Bad.Select(b => b + " " + b.Wrong));
			if (Good.Count == 0) return Nobody + ": " + Wrong + "." + From;
			return "Other machines: " + string.Join(", ", Good) + (Bad.Count > 0 ? ". Not there: " + Wrong : "") + "." + From;
		}

		static string[] Split(string List)
		{
			return List.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
		}

		// <folder>\main\22.windows has a file for each machine, with its address as the name.
		List<Helper> ReadFolders(string[] Roots, out string Problem)
		{
			var Found = new List<Helper>();
			string Said = "";
			foreach (string Root in Roots)
			{
				string Why = null;
				Task<List<Helper>> T = Task.Factory.StartNew(() => ReadFolder(Root, out Why), TaskCreationOptions.LongRunning);
				// A share on a machine that is off can take half a minute.
				if (!T.Wait(FolderPatience)) Said = "the shared folder " + Root + " doesn't answer";
				else if (T.Result == null) Said = "the shared folder " + Root + " can't be read: " + Why.TrimEnd('.');
				else Found.AddRange(T.Result);
			}
			Problem = Said;
			return Found;
		}

		List<Helper> ReadFolder(string Root, out string Why)
		{
			Why = null;
			try
			{
				string Main = Path.Combine(Root, "main");
				if (!Directory.Exists(Main))
				{
					Directory.GetFileSystemEntries(Root); // Says what is wrong with it, if anything.
					return new List<Helper>();
				}
				return Directory.GetDirectories(Main, Protocol > 0 ? Protocol + ".windows" : "*.windows").SelectMany(Directory.GetFiles)
					.Select(f => new Helper { Address = Path.GetFileName(f), Host = HostName(f) }).ToList();
			}
			catch (Exception E) when (E is IOException || E is UnauthorizedAccessException || E is ArgumentException || E is NotSupportedException)
			{
				Why = E.Message.Trim();
				return null;
			}
		}

		static string HostName(string FileName)
		{
			try
			{
				Match M = Regex.Match(File.ReadAllText(FileName), @"^Host Name:[ \t]*(\S+)", RegexOptions.Multiline);
				return M.Groups[1].Value;
			}
			catch (Exception E) when (E is IOException || E is UnauthorizedAccessException) { return ""; }
		}

		static bool LocalAddress(string Address)
		{
			try { return Dns.GetHostAddresses(Dns.GetHostName()).Any(a => a.ToString() == Address); }
			catch (SocketException) { return false; }
		}

		// Null when a worker of the right version is there, otherwise what is wrong.
		string Ask(string Address)
		{
			var Clock = Stopwatch.StartNew();
			using (var C = new TcpClient(AddressFamily.InterNetwork))
				try
				{
					IAsyncResult Going = C.BeginConnect(Address, Port, null, null);
					if (!Going.AsyncWaitHandle.WaitOne(Patience)) return "doesn't answer";
					C.EndConnect(Going);
					if (Protocol == 0) return null;
					byte[] Hello = Greeting();
					C.Client.Send(Hello);
					// Older ones of the same version say nothing until there is work.
					if (!C.Client.Poll(Math.Max(500, Patience - (int)Clock.ElapsedMilliseconds) * 1000, SelectMode.SelectRead)) return null;
					try { if (C.Client.Receive(Hello) > 0) return null; }
					catch (SocketException) { }
					return "hangs up, so it has another version of FASTBuild";
				}
				catch (SocketException E)
				{
					switch (E.SocketErrorCode)
					{
						case SocketError.ConnectionRefused: return "is on, but FASTBuild's worker isn't running there or refuses this machine";
						case SocketError.TimedOut: case SocketError.HostUnreachable: case SocketError.NetworkUnreachable: case SocketError.HostDown: return "doesn't answer";
						case SocketError.HostNotFound: case SocketError.NoData: case SocketError.TryAgain: return "isn't a name anybody knows";
						default: return "can't be reached (" + E.Message + ")";
					}
				}
		}

		// What FBuild says first (MsgConnection in its Protocol.h), with no work to give.
		byte[] Greeting()
		{
			var B = new byte[4 + 80];
			B[0] = 80; // The size of what follows.
			B[4] = 1; // MSG_CONNECTION
			B[5] = 80;
			BitConverter.GetBytes(Protocol).CopyTo(B, 8);
			B[17] = 5; // The minor version.
			Encoding.ASCII.GetBytes("msfastbuild").CopyTo(B, 20);
			return B;
		}
	}
}
