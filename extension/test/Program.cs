// extensiontest: tests the log reader and the parser for errors, then
// extensiontest picture LOG PNG [TEXT] draws the window with a log, and with what it says about other machines.
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using msfastbuild.Extension;

static class Program
{
	static int Failed;

	static void Check(string What, object Is, object Want)
	{
		bool Good = Equals(Convert.ToString(Is), Convert.ToString(Want));
		Console.WriteLine((Good ? "ok    " : "FAIL  ") + What + (Good ? "" : "\n        is:   " + Is + "\n        want: " + Want));
		if (!Good) Failed++;
	}

	[STAThread]
	static int Main(string[] Args)
	{
		if (Args.Length >= 3 && Args[0] == "picture") return Picture(Args[1], Args[2], Args.Length > 3 ? Args[3] : "");
		Logs();
		Errors();
		Arguments();
		Machines();
		HelperTests.Run(Check);
		Console.WriteLine(Failed == 0 ? "all passed" : Failed + " failed");
		return Failed == 0 ? 0 : 1;
	}

	static void Machines()
	{
		Func<string, int, int, System.Collections.Generic.IEnumerable<string>> Jobs = (Name, Good, Bad) =>
			Enumerable.Range(0, Good).Select(i => "1 FINISH_JOB SUCCESS " + Name + " \"C:\\g" + Name + i + ".obj\" \"\"").Concat(
			Enumerable.Range(0, Bad).Select(i => "1 FINISH_JOB ERROR " + Name + " \"C:\\b" + Name + i + ".obj\" \"PROBLEM: x\fc:\\tmp\\a.cc: fatal error C1902: Program database manager mismatch\f\""));
		Func<System.Collections.Generic.IEnumerable<string>[], string> Broken = L => string.Join(" ", msfastbuild.Machine.Broken(msfastbuild.Machine.Read(L.SelectMany(l => l))).Select(m => m.Name));
		Check("one machine fails everything", Broken(new[] { Jobs("local", 300, 0), Jobs("10.0.0.2", 135, 0), Jobs("10.0.0.3", 0, 851) }), "10.0.0.3");
		Check("two machines do", Broken(new[] { Jobs("local", 300, 0), Jobs("10.0.0.2", 0, 400), Jobs("10.0.0.3", 0, 400) }), "10.0.0.2 10.0.0.3");
		Check("one fails a part", Broken(new[] { Jobs("local", 300, 2), Jobs("10.0.0.3", 60, 40) }), "10.0.0.3");
		Check("a mistake in a header", Broken(new[] { Jobs("local", 20, 80), Jobs("10.0.0.2", 20, 90), Jobs("10.0.0.3", 5, 70) }), "");
		Check("a mistake everywhere, and little was done here", Broken(new[] { Jobs("local", 1, 1), Jobs("10.0.0.3", 0, 23) }), "");
		Check("a mistake in one file", Broken(new[] { Jobs("local", 20, 0), Jobs("10.0.0.3", 20, 1) }), "");
		Check("this machine is never left out", Broken(new[] { Jobs("local", 0, 20), Jobs("10.0.0.3", 20, 0) }), "");
		Check("what it said", msfastbuild.Machine.Read(Jobs("10.0.0.3", 0, 1)).Single().Said, "fatal error C1902: Program database manager mismatch");
		Check("in the window", BrokenMachine.Parse("Machine 10.0.0.3 failed 5 of its 5 jobs") + "|" + BrokenMachine.Parse("Machine 10.0.0.3 was right: they fail elsewhere too.") + "|" + (BrokenMachine.Parse("main.cc") == null), "Machine 10.0.0.3 failed 5 of its 5 jobs||True");
	}

	static void Logs()
	{
		string Name = Path.GetTempFileName();
		int Pid = System.Diagnostics.Process.GetCurrentProcess().Id;
		using (var F = new FileStream(Name, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
		{
			Action<string> Write = S => { byte[] B = Encoding.Default.GetBytes(S); F.Write(B, 0, B.Length); F.Flush(); };
			Func<double, string> At = S => (133000000000000000 + (long)(S * 1e7)).ToString();
			var L = new BuildLog(Name);
			Check("an empty log", L.Update() + " " + L.Running, "False False");
			Write(At(0) + " START_BUILD 1 " + Pid + "\n" + At(1) + " START_JOB local \"C:\\a b\\one.obj\" \n" + At(1) + " START_JOB local \"C:\\two.obj\" \n" + At(1.5) + " START_JOB 10.0.0.2 \"C:\\three.obj\" \n" + At(2) + " FINISH_JOB SUCC");
			Check("half a line is left for later", L.Update() + " " + L.Running + " " + L.Jobs.Count + " " + L.Count(JobState.Running), "True True 3 3");
			Write("ESS_CACHED local \"C:\\a b\\one.obj\" \"\"\n" + At(2.5) + " START_JOB local \"C:\\four.obj\" \n" + At(3) + " PROGRESS_STATUS 42.500000 \n");
			L.Update();
			Check("a free lane is used again", string.Join(" ", L.Workers.Select(w => w.Name + ":" + w.Lanes.Count)), "local:2 10.0.0.2:1");
			Check("progress", L.Progress, 42.5);
			Write(At(4) + " FINISH_JOB FAILED local \"C:\\two.obj\" \"two.cc(3): error C2065: 'x'\f\fmore\"\n" + At(4) + " FINISH_JOB SUCCESS 10.0.0.2 \"C:\\three.obj\" \"\"\n");
			L.Update();
			Job Two = L.Jobs[1];
			Check("a failed job", Two.State + " " + Two.Start + " " + Two.End + " " + Two.Messages.Replace("\r\n", "|"), "Failed 1 4 two.cc(3): error C2065: 'x'|more");
			Check("nothing new", L.Update(), false);
			Write(At(5) + " STOP_BUILD\n");
			L.Update();
			Check("the end", L.Running + " " + L.Length + " " + L.Jobs[3].State + " " + L.Progress, "False 5 Stopped 100");
			F.SetLength(0);
			F.Position = 0;
			Write(At(60) + " START_BUILD 1 999999\n" + At(61) + " START_JOB local \"C:\\new.obj\" \n");
			L.Update();
			Check("the next build starts over", L.Jobs.Count + " " + L.Jobs[0].FileName + " " + L.Jobs[0].Start, "1 new.obj 1");
			L.Update();
			Check("a killed FBuild", L.Running + " " + L.Jobs[0].State, "False Stopped");
		}
		File.Delete(Name);
	}

	static void Errors()
	{
		Func<string, string> P = S =>
		{
			Diagnostic D = Diagnostic.Parse(S);
			return D == null ? "none" : string.Join("|", D.IsError ? "E" : "W", D.File, D.Line, D.Column, D.Code, D.Text, D.Project);
		};
		Check("brackets in the path", P(@"C:\a (b)\x.cc(12,5): error C2065: 'y': undeclared identifier [C:\a (b)\p.vcxproj]"), @"E|C:\a (b)\x.cc|12|5|C2065|'y': undeclared identifier|C:\a (b)\p.vcxproj");
		Check("cl", P(@"  C:\a b\x.cc(12,5): error C2065: 'y': undeclared identifier [C:\a b\p.vcxproj]"), @"E|C:\a b\x.cc|12|5|C2065|'y': undeclared identifier|C:\a b\p.vcxproj");
		Check("cl by itself", P(@"C:\x.cc(12): fatal error C1083: Cannot open include file: 'z.h': No such file or directory"), "E|C:\\x.cc|12|0|C1083|Cannot open include file: 'z.h': No such file or directory|");
		Check("link", P(@"main.obj : error LNK2019: unresolved external symbol f referenced in function main [C:\p.vcxproj]"), @"E|main.obj|0|0|LNK2019|unresolved external symbol f referenced in function main|C:\p.vcxproj");
		Check("a warning", P(@"3>C:\x.cc(7,1): warning C4996: old"), @"W|C:\x.cc|7|1|C4996|old|");
		Check("MSBuild", P(@"C:\t.targets(313,5): error MSB3073: The command ""x"" exited with code 1. [C:\p.vcxproj]"), @"E|C:\t.targets|313|5|MSB3073|The command ""x"" exited with code 1.|C:\p.vcxproj");
		Check("no error", P("    0 errors, 1 warning"), "none");
	}

	static void Arguments()
	{
		var R = new BuildRequest { Solution = @"C:\a b\My App.sln", Configuration = "Release MT", Platform = "x64", FBuild = @"C:\f\FBuild.exe", FBuildArguments = "-dist", VisualStudio = @"C:\VS 18\" };
		Check("where the .bff goes", R.BuildFile, @"C:\a b\.vs\msfastbuild\My_App-Release_MT-x64\build.bff");
		Check("arguments", R.Arguments("E"), @"-s ""C:\a b\My App.sln"" -c ""Release MT"" -f x64 -o ""C:\a b\.vs\msfastbuild\My_App-Release_MT-x64\build.bff"" -b C:\f\FBuild.exe --host E -v ""C:\VS 18"" ""-a-monitor -noprogress -dist""");
	}

	static int Picture(string Log, string Png, string Alone)
	{
		var V = new MonitorView { FileName = Log, Background = Brushes.White, Alone = Alone };
		TextElementColor(V);
		V.Refresh();
		var S = new Size(1400, 700);
		V.Measure(S);
		V.Arrange(new Rect(S));
		V.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
		var B = new RenderTargetBitmap(1400, 700, 96, 96, PixelFormats.Pbgra32);
		B.Render(V);
		var E = new PngBitmapEncoder();
		E.Frames.Add(BitmapFrame.Create(B));
		using (FileStream F = File.Create(Png)) E.Save(F);
		return 0;
	}

	static void TextElementColor(DependencyObject O)
	{
		System.Windows.Documents.TextElement.SetForeground(O, Brushes.Black);
	}
}
