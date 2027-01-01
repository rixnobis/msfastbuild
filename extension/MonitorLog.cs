// MonitorLog.cs - reads the log FBuild writes with -monitor, while it is written.
//
// One event per line: a FILETIME, then one of
//   START_BUILD version pid
//   START_JOB worker "output"
//   FINISH_JOB result worker "output" "messages"
//   PROGRESS_STATUS percent
//   STOP_BUILD
// FASTBuildMonitor by Yassine Riahi and Liam Flookes, which the log was made for, showed how to read it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace msfastbuild.Extension
{
	public enum JobState { Running, Built, Cached, Prepared, Failed, Lost, Stopped }

	public sealed class Job
	{
		public string Name, Worker;
		public string FileName { get { return Path.GetFileName(Name); } }
		public double Start, End = -1; // Seconds since the build started.
		public JobState State;
		public string Messages = "";
	}

	public sealed class Worker
	{
		public string Name;
		public readonly List<List<Job>> Lanes = new List<List<Job>>(); // Jobs that don't overlap, in order.
	}

	public sealed class BuildLog
	{
		public const string LocalName = "local";
		public static readonly string DefaultFile = Path.Combine(BuildRunner.Temp, "FastBuild", "FastBuildLog.log");

		readonly string FileName;
		string FirstLine = "";
		long Position;
		readonly List<byte> Rest = new List<byte>();
		readonly Dictionary<string, List<Job>> Open = new Dictionary<string, List<Job>>(StringComparer.OrdinalIgnoreCase);
		int Pid;
		long StartTime;
		double LastEvent;

		public readonly List<Worker> Workers = new List<Worker>();
		public readonly List<Job> Jobs = new List<Job>();
		public bool Running { get; private set; }
		public DateTime Started { get { return StartTime == 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(StartTime); } }
		public double Progress { get; private set; }

		public BuildLog(string FileName = null)
		{
			this.FileName = FileName ?? DefaultFile;
		}

		// How long the build has been going, or how long it took.
		public double Length
		{
			get { return Running ? Math.Max(LastEvent, Seconds(DateTime.UtcNow.ToFileTimeUtc())) : LastEvent; }
		}

		public int Count(JobState State)
		{
			return Jobs.Count(j => j.State == State);
		}

		// Reads what was added since the last time. True when there is something new to show.
		public bool Update()
		{
			byte[] Added;
			try
			{
				using (var S = new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				{
					// The next build starts the same file over.
					string First = ReadFirstLine(S);
					if (First != FirstLine || S.Length < Position)
					{
						Clear();
						FirstLine = First;
					}
					if (First.Length == 0) return false;
					S.Position = Position;
					Added = new byte[S.Length - Position];
					int Got = 0, N;
					while (Got < Added.Length && (N = S.Read(Added, Got, Added.Length - Got)) > 0) Got += N;
					Array.Resize(ref Added, Got);
				}
			}
			catch (IOException) { return false; }
			catch (UnauthorizedAccessException) { return false; }
			Position += Added.Length;
			bool Changed = false;
			foreach (byte B in Added)
			{
				if (B != '\n') { Rest.Add(B); continue; }
				Read(Encoding.Default.GetString(Rest.ToArray()));
				Rest.Clear();
				Changed = true;
			}
			// A build that was killed writes no STOP_BUILD.
			if (!Changed && Running && !IsAlive(Pid))
			{
				Stop();
				Changed = true;
			}
			return Changed;
		}

		static string ReadFirstLine(Stream S)
		{
			var Bytes = new byte[80];
			string Text = Encoding.ASCII.GetString(Bytes, 0, S.Read(Bytes, 0, Bytes.Length));
			int End = Text.IndexOf('\n');
			return End < 0 ? "" : Text.Substring(0, End);
		}

		static bool IsAlive(int Pid)
		{
			try
			{
				using (Process P = Process.GetProcessById(Pid)) return !P.HasExited;
			}
			catch (ArgumentException) { return false; }
			catch (Exception E) when (E is InvalidOperationException || E is System.ComponentModel.Win32Exception) { return true; }
		}

		void Clear()
		{
			Position = 0;
			Rest.Clear();
			Open.Clear();
			Workers.Clear();
			Jobs.Clear();
			Running = false;
			StartTime = 0;
			Progress = LastEvent = 0;
		}

		double Seconds(long FileTime)
		{
			return Math.Max(0, (FileTime - StartTime) / 1e7);
		}

		static List<string> Split(string Line)
		{
			var Parts = new List<string>();
			for (int I = 0; I < Line.Length;)
			{
				if (Line[I] == ' ' || Line[I] == '\r') { I++; continue; }
				bool Quoted = Line[I] == '"';
				int End = Quoted ? Line.IndexOf('"', I + 1) : Line.IndexOf(' ', I);
				if (End < 0) End = Line.Length;
				Parts.Add(Quoted ? Line.Substring(I + 1, End - I - 1) : Line.Substring(I, End - I));
				I = End + 1;
			}
			return Parts;
		}

		void Read(string Line)
		{
			List<string> P = Split(Line);
			long Time;
			if (P.Count < 2 || !long.TryParse(P[0], NumberStyles.None, CultureInfo.InvariantCulture, out Time)) return;
			if (P[1] == "START_BUILD" && P.Count >= 4)
			{
				StartTime = Time;
				int.TryParse(P[3], out Pid);
				Running = true;
				return;
			}
			if (!Running) return;
			LastEvent = Math.Max(LastEvent, Seconds(Time));
			switch (P[1])
			{
				case "STOP_BUILD":
					Progress = 100;
					Stop();
					break;
				case "PROGRESS_STATUS":
					double Percent;
					if (P.Count >= 3 && double.TryParse(P[2], NumberStyles.Float, CultureInfo.InvariantCulture, out Percent)) Progress = Percent;
					break;
				case "START_JOB":
					if (P.Count >= 4) StartJob(P[2], P[3], Seconds(Time));
					break;
				case "FINISH_JOB":
					if (P.Count >= 5) FinishJob(P[2], P[3], P[4], P.Count > 5 ? P[5] : "", Seconds(Time));
					break;
			}
		}

		void StartJob(string WorkerName, string Name, double Time)
		{
			Worker W = Workers.Find(w => w.Name == WorkerName);
			if (W == null)
			{
				W = new Worker { Name = WorkerName };
				if (WorkerName == LocalName) Workers.Insert(0, W); else Workers.Add(W);
			}
			List<Job> Lane = W.Lanes.Find(l => l[l.Count - 1].End >= 0);
			if (Lane == null) W.Lanes.Add(Lane = new List<Job>());
			var J = new Job { Name = Name, Worker = WorkerName, Start = Time };
			Lane.Add(J);
			Jobs.Add(J);
			List<Job> Same;
			if (!Open.TryGetValue(Name, out Same)) Open[Name] = Same = new List<Job>();
			Same.Add(J);
		}

		void FinishJob(string Result, string WorkerName, string Name, string Messages, double Time)
		{
			List<Job> Same;
			if (!Open.TryGetValue(Name, out Same)) return;
			Job J = Same.Find(j => j.Worker == WorkerName);
			if (J == null) return;
			Same.Remove(J);
			J.End = Time;
			J.Messages = Messages.Replace("\f\f", "\f").Replace("\f", Environment.NewLine).Trim();
			switch (Result)
			{
				case "SUCCESS": case "SUCCESS_COMPLETE": J.State = JobState.Built; break;
				case "SUCCESS_CACHED": J.State = JobState.Cached; break;
				case "SUCCESS_PREPROCESSED": J.State = JobState.Prepared; break;
				case "TIMEOUT": J.State = JobState.Lost; break;
				case "ABORTED": J.State = JobState.Stopped; break;
				default: J.State = JobState.Failed; break;
			}
		}

		void Stop()
		{
			foreach (Job J in Open.Values.SelectMany(l => l))
			{
				J.End = Math.Max(J.Start, LastEvent);
				J.State = JobState.Stopped;
			}
			Open.Clear();
			Running = false;
		}
	}
}
