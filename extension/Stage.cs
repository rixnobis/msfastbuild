// Stage.cs - what a build is doing while FBuild's log says nothing about it: before FBuild, after it, and how it ended.
using System;
using System.Diagnostics;

namespace msfastbuild.Extension
{
	// Set by whoever builds, from any thread. The window asks a few times a second.
	public sealed class Stage
	{
		readonly object Lock = new object();
		readonly Stopwatch Clock = new Stopwatch();
		string Doing_ = "", Result_ = "";

		public DateTime Began { get; private set; } // UTC. A log from before this is about another build.
		public bool Known { get { return Began != DateTime.MinValue; } }
		public bool Running { get { lock (Lock) return Clock.IsRunning; } }
		public double Seconds { get { lock (Lock) return Clock.Elapsed.TotalSeconds; } }
		public bool Cancelling { get; private set; }
		public string Doing { get { lock (Lock) return Cancelling ? "Cancelling" : Doing_; } }
		public string Result { get { lock (Lock) return Result_; } }

		public void Begin()
		{
			lock (Lock)
			{
				Began = DateTime.UtcNow;
				Doing_ = "Getting ready";
				Result_ = "";
				Cancelling = false;
				Clock.Restart();
			}
		}

		public void Cancel()
		{
			lock (Lock) Cancelling = Clock.IsRunning;
		}

		public void End(string Result)
		{
			lock (Lock)
			{
				if (!Clock.IsRunning) return;
				Clock.Stop();
				Result_ = Result;
			}
		}

		// A line msfastbuild printed.
		public void Read(string Line)
		{
			string What = Parse(Line);
			if (What != null) lock (Lock) Doing_ = What;
		}

		public static string Parse(string Line)
		{
			Func<string, bool> Is = Begin => Line.StartsWith(Begin, StringComparison.Ordinal);
			return Is("Asking MSBuild for its command lines") ? "Reading the projects"
				: Is("Another msfastbuild builds this") ? "Waiting for another build of this solution"
				: Is("The other msfastbuild is done") ? "Getting ready"
				: Is("MSBuild asked for 0 objects and 0 ") ? "MSBuild finishes the build"
				: Is("MSBuild asked for ") ? "Starting FASTBuild"
				: Is("MSBuild builds alone: ") || Is("Can't run ") ? "MSBuild builds alone" : null;
		}
	}
}
