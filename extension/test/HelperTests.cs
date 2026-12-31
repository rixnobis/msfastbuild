// What is said about other machines, with made-up ones on this computer. 127.0.0.2 and up are this computer too.
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using msfastbuild;

static class HelperTests
{
	enum Kind { Works, HangsUp, SaysNothing }

	// A worker, or something that isn't one, at an address on a port they all share.
	static TcpListener Listen(string Address, int Port, Kind What)
	{
		var L = new TcpListener(IPAddress.Parse(Address), Port);
		L.Start();
		new Thread(() =>
		{
			try
			{
				while (true)
				{
					TcpClient C = L.AcceptTcpClient();
					var Got = new byte[84];
					int N = 0, One;
					while (N < Got.Length && (One = C.GetStream().Read(Got, N, Got.Length - N)) > 0) N += One;
					bool Right = N == 84 && Got[0] == 80 && Got[4] == 1 && BitConverter.ToInt32(Got, 8) == 22 && BitConverter.ToInt32(Got, 12) == 0;
					if (What == Kind.HangsUp || !Right) C.Close();
					else if (What == Kind.Works) C.GetStream().Write(new byte[] { 8, 0, 0, 0, 12, 8, 0, 0, 115, 0, 22, 5 }, 0, 12);
				}
			}
			catch (Exception E) when (E is SocketException || E is IOException || E is InvalidOperationException) { }
		}) { IsBackground = true }.Start();
		return L;
	}

	public static void Run(Action<string, object, object> Check)
	{
		string Share = Path.Combine(Path.GetTempPath(), "helpers-" + Guid.NewGuid().ToString("N"));
		string List = Path.Combine(Share, "main", "22.windows");
		Directory.CreateDirectory(Share);
		TcpListener Works = Listen("127.0.0.2", 0, Kind.Works);
		int Port = ((IPEndPoint)Works.LocalEndpoint).Port;
		var All = new[] { Works, Listen("127.0.0.3", Port, Kind.HangsUp), Listen("127.0.0.4", Port, Kind.SaysNothing) };
		Func<string, string, string> Report = (Named, Folders) =>
			new Helpers { Named = Named, Folders = Folders, Port = Port, Patience = 3000, IsMe = a => a == "127.0.0.9" }.Report().Replace(Share, "SHARE");
		const string Refuses = " is on, but FASTBuild's worker isn't running there or refuses this machine";
		const string Variable = " Listed in the environment variable FASTBUILD_WORKERS.";
		const string OnlyVariable = " FASTBuild asks only the machines in the environment variable FASTBUILD_WORKERS while that is set, and not those in the shared folder.";
		try
		{
			Check("nothing is set up", Report("", ""), "No other machine helps: no shared folder is set, and the environment variable FASTBUILD_WORKERS names none.");
			Check("an empty shared folder", Report(" ; ", Share), "No other machine helps: none is listed in SHARE.");
			string Gone = Report("", Path.Combine(Share, "gone"));
			Check("no such folder", Gone.StartsWith("No other machine helps: the shared folder SHARE" + Path.DirectorySeparatorChar + "gone can't be read: ") && Gone.EndsWith("."), true);

			Check("named and it works", Report("127.0.0.2", ""), "Other machines: 127.0.0.2.");
			Check("one that says nothing yet", Report("127.0.0.4", ""), "Other machines: 127.0.0.4.");
			Check("named, but there is no worker", Report("127.0.0.5", ""), "No other machine helps: 127.0.0.5" + Refuses + "." + Variable);
			// Set aside for documentation, so nobody has it.
			Check("named and switched off", Report("192.0.2.1", ""), "No other machine helps: 192.0.2.1 doesn't answer." + Variable);
			Check("a name nobody has", Report("nobody.invalid", ""), "No other machine helps: nobody.invalid isn't a name anybody knows." + Variable);
			Check("another version", Report("127.0.0.3", ""), "No other machine helps: 127.0.0.3 hangs up, so it has another version of FASTBuild." + Variable);
			Check("one of three", Report("127.0.0.5;127.0.0.2; 127.0.0.3", ""), "Other machines: 127.0.0.2. Not there: 127.0.0.5" + Refuses + ", 127.0.0.3 hangs up, so it has another version of FASTBuild." + Variable);

			Directory.CreateDirectory(List);
			File.WriteAllText(Path.Combine(List, "127.0.0.9"), "Version: v1.15\r\nHost Name: me\r\n");
			Check("only this machine", Report("", Share), "No other machine helps: only this one is listed in SHARE.");
			File.WriteAllText(Path.Combine(List, "127.0.0.5"), "Version: v1.15\r\nUser: x\r\nHost Name: old\r\n");
			Check("a file left behind", Report("", Share), "No other machine helps: old (127.0.0.5)" + Refuses + ". Listed in SHARE.");
			File.WriteAllText(Path.Combine(List, "127.0.0.2"), "Version: v1.15\r\nHost Name: good\r\n");
			Check("and one that works", Report("", Share), "Other machines: good (127.0.0.2). Not there: old (127.0.0.5)" + Refuses + ". Listed in SHARE.");
			Check("the variable hides the folder", Report("127.0.0.5", Share), "No other machine helps: old (127.0.0.5)" + Refuses + "." + OnlyVariable);
			File.Delete(Path.Combine(List, "127.0.0.5"));
			Check("all is well", Report("", Share), "Other machines: good (127.0.0.2).");
			Check("another FASTBuild looks in its own folder", new Helpers { Folders = Share, Port = Port, Protocol = 23, IsMe = a => false }.Report().Replace(Share, "SHARE"), "No other machine helps: none is listed in SHARE.");
		}
		finally
		{
			foreach (TcpListener L in All) L.Stop();
			Directory.Delete(Share, true);
		}
	}
}
