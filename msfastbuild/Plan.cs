// Plan.cs - what a build consists of: one list of commands. Record.cs makes it, BffWriter.cs and NinjaWriter.cs write it out.
// Nothing here or in Record.cs may depend on the program that runs the build.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace msfastbuild
{
	public enum StepKind { Precompile, Compile, Resource, Library, Dll, Program }

	// One command that makes one file. All paths are full paths and arguments are not quoted.
	public class Step
	{
		public StepKind Kind;
		public string Tool;
		public string Directory;
		public List<string> Environment = new List<string>(); // "NAME=value"
		public List<string> Options = new List<string>();     // Without inputs and outputs.
		public List<string> Inputs = new List<string>();      // The source file, or what is linked.
		public List<string> SystemLibraries = new List<string>(); // Bare names the linker finds by itself.
		public string Output;
		public string Call; // Stands for the options and environment MSBuild used, to see later whether it still uses them.
		public bool LibrariesFirst; // Whether libraries from elsewhere come before what other steps make.
		public string Precompiled; // The .pch: a second output of Precompile, an input of a Compile that uses it.
		public string Before, Behind; // A command file to run first, with the tool standing behind Tool then. See Record.RunFirst.
		public string[] Project; // Path, configuration and platform, only with Before.
		public List<string> Reads = new List<string>(); // What a compiler reads and no list of includes names: rule sets.
		public string ImportLibrary; // A second output of Dll, sometimes of Program.

		public bool Compiles { get { return Kind <= StepKind.Resource; } }

		public IEnumerable<string> Outputs
		{
			get
			{
				yield return Output;
				if (Kind == StepKind.Precompile) yield return Precompiled;
				if (ImportLibrary != null) yield return ImportLibrary;
			}
		}

		public IEnumerable<string> AllInputs
		{
			get { return Kind == StepKind.Compile && Precompiled != null ? Inputs.Concat(new[] { Precompiled }) : Inputs; }
		}
	}

	public class Plan
	{
		// In an order in which they can run.
		public List<Step> Steps = new List<Step>();
		public List<string> Skipped = new List<string>();
		// Files MSBuild makes in its last pass. They may be there already, but from the last time.
		public readonly HashSet<string> Left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// Takes out what can't be built from this list and puts makers before users.
		public void Settle()
		{
			var MadeBy = new Dictionary<string, Step>(StringComparer.OrdinalIgnoreCase);
			foreach (Step S in Steps.ToList())
			{
				string Taken = S.Outputs.FirstOrDefault(MadeBy.ContainsKey);
				if (Taken != null)
				{
					Step First = MadeBy[Taken];
					if (S.Kind != First.Kind || !S.Inputs.SequenceEqual(First.Inputs, StringComparer.OrdinalIgnoreCase))
						Skipped.Add(Taken + " is made twice");
					Steps.Remove(S);
					continue;
				}
				foreach (string O in S.Outputs) MadeBy[O] = S;
			}

			var Ordered = new List<Step>();
			var State = new Dictionary<Step, bool?>(); // null while its inputs are visited, then whether it can be built
			Func<Step, bool> Visit = null;
			Visit = S =>
			{
				bool? Known;
				if (State.TryGetValue(S, out Known)) return Known == true;
				State[S] = null;
				foreach (string Input in S.AllInputs)
				{
					Step Maker;
					bool Made = MadeBy.TryGetValue(Input, out Maker) && Maker != S;
					if (Made ? Visit(Maker) : File.Exists(Input) && !Left.Contains(Input)) continue;
					Skipped.Add(S.Output + ": it needs " + Input + (Made ? "" : ", which another step makes"));
					State[S] = false;
					Left.UnionWith(S.Outputs);
					return false;
				}
				Ordered.Add(S);
				State[S] = true;
				return true;
			};
			foreach (Step S in Steps.OrderBy(s => s.Kind)) Visit(S);
			Steps = Ordered;
		}

		public void Report()
		{
			Console.WriteLine("MSBuild asked for " + Steps.Count(s => s.Compiles) + " objects and " + Steps.Count(s => !s.Compiles) + " libraries and programs that can be built first.");
			foreach (string S in Skipped)
				Console.WriteLine("Left to MSBuild: " + S);
		}
	}
}
