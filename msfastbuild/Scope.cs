// Scope.cs - decides how much of each project FASTBuild builds and what is left to MSBuild.
// FASTBuild goes first, so it must not touch a project whose sources or headers MSBuild has yet to make.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.Build.Evaluation;

namespace msfastbuild
{
	public enum Part
	{
		None,    // MSBuild builds the project.
		Objects, // FASTBuild compiles, MSBuild links.
		All
	}

	public static class Scope
	{
		static readonly StringComparer NoCase = StringComparer.OrdinalIgnoreCase;

		// Assembler items make objects of their own project and nothing another compile could need.
		static readonly HashSet<string> AssemblerItems = new HashSet<string>(NoCase) { "MASM", "NASM", "MARMASM", "YASM" };
		// Handled by msfastbuild, or by MSBuild after the build without a compile or link noticing.
		static readonly HashSet<string> PlainItems = new HashSet<string>(NoCase) { "ClCompile", "ResourceCompile", "EmbeddedResource", "CustomBuild", "FxCompile" };

		public static void Decide(List<msfastbuild.MSFBProject> Projects)
		{
			var Generates = new HashSet<msfastbuild.MSFBProject>();
			foreach (var P in Projects)
				if (Own(P))
					Generates.Add(P);

			// References can be listed in any order, so repeat until nothing moves.
			for (bool Changed = true; Changed;)
			{
				Changed = false;
				foreach (var P in Projects)
				{
					if (!Generates.Contains(P))
					{
						var From = P.References.FirstOrDefault(Generates.Contains);
						if (From != null)
						{
							Generates.Add(P);
							Lower(P, Part.None, "it depends on " + NameOf(From) + ", which may make files it compiles");
							Changed = true;
						}
					}
					if (P.Part == Part.All && Links(P))
					{
						var Missing = Libraries(P).FirstOrDefault(l => l.Part != Part.All);
						if (Missing != null)
						{
							Lower(P, Part.Objects, "MSBuild makes " + NameOf(Missing) + ", which it links");
							Changed = true;
						}
					}
				}
			}
		}

		public static string NameOf(msfastbuild.MSFBProject P)
		{
			return Path.GetFileName(P.Proj.FullPath);
		}

		// A project that turned out not to be translatable: MSBuild builds it and links what uses it.
		public static void GiveUp(msfastbuild.MSFBProject P, string Reason, List<msfastbuild.MSFBProject> Projects)
		{
			Lower(P, Part.None, Reason);
			foreach (var User in Projects.Where(u => u.Part == Part.All && Links(u)))
				if (Libraries(User).Contains(P))
					Lower(User, Part.Objects, "MSBuild makes " + NameOf(P) + ", which it links");
		}

		// Library items name files for the linker, beside the options.
		public static IEnumerable<string> LibraryItems(Project P)
		{
			return Built(P, "Library").Select(i => i.EvaluatedInclude);
		}

		// The projects whose libraries MSBuild links without being told in the options. A static library passes on
		// those of its own references that ask for it.
		public static IEnumerable<msfastbuild.MSFBProject> LinkedProjects(msfastbuild.MSFBProject P)
		{
			var Found = new List<msfastbuild.MSFBProject>();
			Action<msfastbuild.MSFBProject> Add = null;
			Add = From =>
			{
				foreach (var R in From.LinkReferences.Where(r => !Found.Contains(r)))
				{
					Found.Add(R);
					if (TypeOf(R) == "StaticLibrary")
						Add(R);
				}
			};
			Add(P);
			return Found;
		}

		// Matches the libraries named in linker options with the files the other projects make. Such a project is
		// needed first, and nothing else may say so: CMake switches the linking of references off.
		public static void FindNamedLibraries(List<msfastbuild.MSFBProject> Projects)
		{
			var MadeBy = new Dictionary<string, msfastbuild.MSFBProject>(NoCase);
			foreach (var P in Projects)
			{
				string File = TypeOf(P) == "StaticLibrary" ? Setting(P.Proj, "Lib", "OutputFile") : Links(P) ? Setting(P.Proj, "Link", "ImportLibrary") : "";
				if (File.Length > 0)
					MadeBy[Path.GetFullPath(Path.Combine(P.Proj.DirectoryPath, File))] = P;
			}
			foreach (var P in Projects)
			{
				string Tool = TypeOf(P) == "StaticLibrary" ? "Lib" : Links(P) ? "Link" : null;
				if (Tool == null) continue;
				string[] Dirs = new[] { "." }.Concat(List(Setting(P.Proj, Tool, "AdditionalLibraryDirectories"))).Where(d => d.IndexOfAny(new[] { '%', '$', '"' }) < 0).ToArray();
				foreach (string Name in List(Setting(P.Proj, Tool, "AdditionalDependencies")).Concat(LibraryItems(P.Proj)))
				{
					if (P.NamedLibraries.ContainsKey(Name) || Name.IndexOfAny(new[] { '%', '$', '"' }) >= 0) continue;
					msfastbuild.MSFBProject Maker = null;
					if (!Dirs.Any(d => MadeBy.TryGetValue(Path.GetFullPath(Path.Combine(P.Proj.DirectoryPath, d, Name)), out Maker)) || Maker == P) continue;
					P.NamedLibraries[Name] = Maker;
					if (!P.References.Contains(Maker))
						P.References.Add(Maker);
				}
			}
		}

		// FASTBuild wants a node defined before it is used.
		public static List<msfastbuild.MSFBProject> InBuildOrder(List<msfastbuild.MSFBProject> Projects)
		{
			var Ordered = new List<msfastbuild.MSFBProject>();
			var Seen = new HashSet<msfastbuild.MSFBProject>();
			Action<msfastbuild.MSFBProject> Add = null;
			Add = P =>
			{
				if (!Seen.Add(P)) return;
				P.References.ForEach(Add);
				Ordered.Add(P);
			};
			Projects.ForEach(Add);
			return Ordered;
		}

		static IEnumerable<string> List(string Value)
		{
			return Value.Split(';').Select(v => v.Trim()).Where(v => v.Length > 0);
		}

		static string Setting(Project P, string Tool, string Name)
		{
			ProjectItemDefinition Definition;
			return P.ItemDefinitions.TryGetValue(Tool, out Definition) ? Definition.GetMetadataValue(Name).Trim() : "";
		}

		static void Lower(msfastbuild.MSFBProject P, Part To, string Reason)
		{
			if (P.Part <= To) return;
			P.Part = To;
			P.Reason = Reason;
		}

		static string TypeOf(msfastbuild.MSFBProject P)
		{
			return P.Proj.GetPropertyValue("ConfigurationType");
		}

		static bool Links(msfastbuild.MSFBProject P)
		{
			string Type = TypeOf(P);
			return Type != "StaticLibrary" && Type != "Utility" && Type != "Makefile";
		}

		// Every library reachable through references, as a static library passes its own on.
		static IEnumerable<msfastbuild.MSFBProject> Libraries(msfastbuild.MSFBProject P)
		{
			var Seen = new HashSet<msfastbuild.MSFBProject>();
			var Todo = new Stack<msfastbuild.MSFBProject>(P.References);
			while (Todo.Count > 0)
			{
				var R = Todo.Pop();
				if (!Seen.Add(R)) continue;
				foreach (var Next in R.References)
					Todo.Push(Next);
				if (TypeOf(R) == "StaticLibrary" || TypeOf(R) == "DynamicLibrary")
					yield return R;
			}
		}

		static bool IsTrue(string Value)
		{
			return string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase);
		}

		static IEnumerable<ProjectItem> Built(Project P, string Type)
		{
			return P.GetItems(Type).Where(i => !IsTrue(i.GetMetadataValue("ExcludedFromBuild")));
		}

		static bool HasCommand(Project P, string Event)
		{
			ProjectItemDefinition Definition;
			return P.GetItems(Event).Any(i => i.GetMetadataValue("Command").Trim().Length > 0)
				|| P.ItemDefinitions.TryGetValue(Event, out Definition) && Definition.GetMetadataValue("Command").Trim().Length > 0;
		}

		// CMake puts this step on every CMakeLists.txt to run itself again. It makes no source or header;
		// when it has something to do, MSBuild does it after the build.
		static bool IsCMakeCheck(ProjectItem Item)
		{
			string[] Outputs = Item.GetMetadataValue("Outputs").Split(';').Select(o => o.Trim()).Where(o => o.Length > 0).ToArray();
			return Outputs.Length > 0 && Outputs.All(o => o.Replace('\\', '/').EndsWith("/CMakeFiles/generate.stamp", StringComparison.OrdinalIgnoreCase));
		}

		// What the project itself asks for. True when it may make files that others compile.
		static bool Own(msfastbuild.MSFBProject M)
		{
			Project P = M.Proj;
			if (M.MissingReference != null)
			{
				Lower(M, Part.None, "its reference " + M.MissingReference + " can't be read");
				return true;
			}
			if (!string.Equals(Path.GetExtension(P.FullPath), ".vcxproj", StringComparison.OrdinalIgnoreCase))
			{
				Lower(M, Part.None, "it is not a C++ project");
				return true;
			}
			string Type = TypeOf(M);
			if (Type == "Makefile")
			{
				Lower(M, Part.None, "it runs its own build command");
				return true;
			}

			var Steps = Built(P, "CustomBuild").Where(i => i.GetMetadataValue("Command").Trim().Length > 0).ToList();
			var Step = Steps.FirstOrDefault(i => !IsCMakeCheck(i));
			if (Step != null)
			{
				Lower(M, Part.None, "custom build step on " + Step.EvaluatedInclude);
				return true;
			}
			if (HasCommand(P, "CustomBuildStep"))
			{
				Lower(M, Part.None, "custom build step of the project");
				return true;
			}
			foreach (string Item in P.GetItems("AvailableItemName").Where(i => i.GetMetadataValue("Targets").Length > 0).Select(i => i.EvaluatedInclude).Distinct(NoCase))
				if (!PlainItems.Contains(Item) && !AssemblerItems.Contains(Item) && Built(P, Item).Any())
				{
					Lower(M, Part.None, Item + " items");
					return true;
				}
			if (Built(P, "FxCompile").Any(i => i.GetMetadataValue("HeaderFileOutput").Trim().Length > 0))
			{
				Lower(M, Part.None, "shaders compiled to headers");
				return true;
			}
			var Module = Built(P, "ClCompile").FirstOrDefault(i => i.GetMetadataValue("CompileAs").StartsWith("CompileAsCppModule") || i.GetMetadataValue("CompileAs") == "CompileAsHeaderUnit"
				|| NoCase.Equals(Path.GetExtension(i.EvaluatedInclude), ".ixx") || NoCase.Equals(Path.GetExtension(i.EvaluatedInclude), ".cppm"));
			if (Module != null)
			{
				Lower(M, Part.None, "C++ module " + Module.EvaluatedInclude);
				return true;
			}

			if (Type == "Utility")
			{
				// ZERO_CHECK, CMake's own project for the step above, can also have an event that looks for new files.
				bool Check = Steps.Any(i => i.EvaluatedInclude.EndsWith("generate.stamp.rule", StringComparison.OrdinalIgnoreCase));
				bool Runs = !Check && new[] { "PreBuildEvent", "PreLinkEvent", "PostBuildEvent" }.Any(e => HasCommand(P, e));
				Lower(M, Part.None, Runs ? "it runs a command" : null);
				return Runs;
			}

			string Clr = P.GetPropertyValue("CLRSupport");
			if (Clr.Length > 0 && !string.Equals(Clr, "false", StringComparison.OrdinalIgnoreCase))
			{
				Lower(M, Part.None, "C++/CLI");
				return false;
			}
			string Assembler = AssemblerItems.FirstOrDefault(t => Built(P, t).Any());
			if (Assembler != null)
				Lower(M, Part.Objects, Assembler + " items");
			else if (HasCommand(P, "PreLinkEvent"))
				Lower(M, Part.Objects, "it runs a command before linking");
			else if (Built(P, "Object").Any())
				Lower(M, Part.Objects, "it takes object files as input");
			else if (Type == "StaticLibrary" && (M.NamedLibraries.Count > 0 || LibraryItems(P).Any()))
				Lower(M, Part.Objects, "it takes in another library");
			return false;
		}
	}
}
