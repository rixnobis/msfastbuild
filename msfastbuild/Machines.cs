// Machines.cs - finds other machines on which files don't compile that are fine elsewhere.
// FASTBuild takes the word of a worker that a file has an error. One with a broken compiler fails faster than the others can
// work, so it gets most of the jobs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace msfastbuild
{
	public sealed class Machine
	{
		public const string Local = "local";
		public string Name, Said = "";
		public int Jobs;
		public readonly HashSet<string> Failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		double Rate { get { return (double)Failed.Count / Jobs; } }

		static readonly Regex End = new Regex("^\\d+ FINISH_JOB (\\S+) (\\S+) \"([^\"]*)\" ?\"?(.*)$");

		// FBuild writes this file with -monitor.
		public static string LogFile
		{
			get { return Path.Combine(Environment.GetEnvironmentVariable("FASTBUILD_TEMP_PATH") ?? Path.GetTempPath(), "FastBuild", "FastBuildLog.log"); }
		}

		public static List<Machine> Read(IEnumerable<string> Log)
		{
			var All = new Dictionary<string, Machine>(StringComparer.OrdinalIgnoreCase);
			foreach (string Line in Log)
			{
				Match M = End.Match(Line);
				string Result = M.Groups[1].Value;
				if (!M.Success || Result != "ERROR" && Result != "FAILED" && Result != "SUCCESS") continue;
				Machine W;
				if (!All.TryGetValue(M.Groups[2].Value, out W)) All.Add(M.Groups[2].Value, W = new Machine { Name = M.Groups[2].Value });
				W.Jobs++;
				if (Result == "SUCCESS") continue;
				W.Failed.Add(M.Groups[3].Value);
				if (W.Said.Length > 0) continue;
				string[] Lines = M.Groups[4].Value.TrimEnd('"').Split('\f').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
				W.Said = Lines.FirstOrDefault(l => Regex.IsMatch(l, "\\berror [A-Z]+\\d+")) ?? Lines.LastOrDefault() ?? "";
				// The place is a temporary file over there.
				W.Said = Regex.Replace(W.Said, "^.*?\\b((fatal )?error [A-Z]+\\d+)", "$1");
			}
			return All.Values.ToList();
		}

		// A mistake in the code fails everywhere. A few failures are left to MSBuild, which tries everything again anyway.
		public static List<Machine> Broken(List<Machine> All)
		{
			return All.Where(m => m.Name != Local && m.Failed.Count >= 3 && m.Rate > 0.1 + 3 * Elsewhere(All.Where(o => o != m).ToList())).ToList();
		}

		// How much fails on the best of them. With a job or two each, on all of them together.
		static double Elsewhere(List<Machine> Others)
		{
			if (Others.Any(o => o.Jobs >= 3)) return Others.Where(o => o.Jobs >= 3).Min(o => o.Rate);
			return Others.Count == 0 ? 0 : (double)Others.Sum(o => o.Failed.Count) / Others.Sum(o => o.Jobs);
		}

		public static List<Machine> ReadLog(DateTime Since)
		{
			try
			{
				if (!File.Exists(LogFile) || File.GetLastWriteTimeUtc(LogFile) < Since) return new List<Machine>();
				using (var S = new StreamReader(new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.Default))
					return Read(S.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')));
			}
			catch (Exception E) when (E is IOException || E is UnauthorizedAccessException) { return new List<Machine>(); }
		}
	}
}
