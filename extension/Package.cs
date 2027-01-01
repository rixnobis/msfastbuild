// Package.cs - the commands in Visual Studio.
//
// A build is msfastbuild first and then Visual Studio's own command. When msfastbuild did everything, that finds nothing to do;
// when something went wrong with it, Visual Studio builds as if there were no extension.
using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace msfastbuild.Extension
{
	[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
	[Guid("c92c501f-b554-49b9-a4d6-fd66c4f7cdd2")]
	[ProvideMenuResource("Menus.ctmenu", 1)]
	[ProvideToolWindow(typeof(MonitorWindow), Style = VsDockStyle.Tabbed, Window = ToolWindowGuids80.Outputwindow)]
	[ProvideOptionPage(typeof(Options), "FASTBuild", "General", 0, 0, true)]
	[ProvideUnifiedSettings(@"FASTBuild\General")]
	[ProvideUIContextRule(CppSolution, "C++ solution", "Cpp", new[] { "Cpp" }, new[] { "SolutionHasProjectCapability:VisualC" })]
	[ProvideAutoLoad(CppSolution, PackageAutoLoadFlags.BackgroundLoad)]
	public sealed class FastBuildPackage : AsyncPackage
	{
		const string CppSolution = "d8b13472-9230-4e83-92a1-d584d34e635c";
		static readonly Guid CommandSet = new Guid("90b01735-37c4-401a-ac35-b4f321461b95");
		enum Commands { BuildSolution = 0x100, BuildProject, Cancel, Monitor }

		readonly BuildRunner Runner = new BuildRunner();
		readonly Stage Stage = new Stage();
		DTE2 Dte;
		IVsOutputWindowPane RawPane;
		ErrorListProvider Errors;
		uint PriorityCookie;
		BuildEvents BuildEvents; // Kept, or its events stop.
		bool OwnBuild; // The build Visual Studio does after ours.
		bool Building;
		KeyValuePair<Guid, uint>? PassOn; // The command given back to Visual Studio.

		static string ToolDirectory { get { return Path.Combine(Path.GetDirectoryName(typeof(FastBuildPackage).Assembly.Location), "tool"); } }

		protected override async Task InitializeAsync(CancellationToken Cancellation, IProgress<ServiceProgressData> Progress)
		{
			await JoinableTaskFactory.SwitchToMainThreadAsync(Cancellation);
			Dte = (DTE2)await GetServiceAsync(typeof(DTE));
			Errors = new ErrorListProvider(this) { ProviderName = "FASTBuild", ProviderGuid = CommandSet };

			BuildEvents = Dte.Events.BuildEvents;
			BuildEvents.OnBuildBegin += (Scope, Action) => { if (!OwnBuild) Errors.Tasks.Clear(); };
			BuildEvents.OnBuildDone += (Scope, Action) => OwnBuild = false;

			var Menu = (OleMenuCommandService)await GetServiceAsync(typeof(IMenuCommandService));
			Add(Menu, Commands.BuildSolution, () => Build("", BuildInVisualStudio), C => { C.Visible = true; C.Enabled = CanBuild(); });
			Add(Menu, Commands.BuildProject, () =>
			{
				ThreadHelper.ThrowIfNotOnUIThread();
				Project P = SelectedProject();
				if (P != null) Build(P.FullName, () => BuildInVisualStudio(P));
			}, C =>
			{
				ThreadHelper.ThrowIfNotOnUIThread();
				Project P = SelectedProject();
				C.Visible = true;
				C.Text = "Build " + (P == null ? "Project" : P.Name) + " with FASTBuild";
				C.Enabled = P != null && CanBuild();
			});
			Add(Menu, Commands.Cancel, Cancel, C => C.Enabled = Building);
			Add(Menu, Commands.Monitor, () => ShowMonitor(true), null);

			// Now, so that Visual Studio shows them where they are from now on.
			var Page = (Options)GetDialogPage(typeof(Options));
			UnifiedSettings.Watch(() => JoinableTaskFactory.RunAsync(async () => { await JoinableTaskFactory.SwitchToMainThreadAsync(); Page.LoadSettingsFromStorage(); }).FileAndForget("msfastbuild/options"));

			var Priority = (IVsRegisterPriorityCommandTarget)await GetServiceAsync(typeof(SVsRegisterPriorityCommandTarget));
			if (Priority != null) Priority.RegisterPriorityCommandTarget(0, new First { Package = this }, out PriorityCookie);
		}

		protected override void Dispose(bool Disposing)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			if (Disposing)
			{
				Runner.LetGo();
				if (Errors != null) Errors.Dispose();
			}
			base.Dispose(Disposing);
		}

		static void Add(OleMenuCommandService Menu, Commands Id, Action Do, Action<OleMenuCommand> Query)
		{
			var C = new OleMenuCommand((S, E) => Do(), new CommandID(CommandSet, (int)Id));
			if (Query != null) C.BeforeQueryStatus += (S, E) => Query(C);
			Menu.AddCommand(C);
		}

		bool CanBuild()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			return !Building && Dte.Solution.IsOpen && Dte.Solution.SolutionBuild.BuildState != vsBuildState.vsBuildStateInProgress && Dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode;
		}

		// The folder, when Visual Studio has one open and no solution.
		string OpenFolder()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			var Solution = (IVsSolution)GetService(typeof(SVsSolution));
			object Is;
			if (ErrorHandler.Failed(Solution.GetProperty((int)__VSPROPID7.VSPROPID_IsInOpenFolderMode, out Is)) || !(Is is bool) || !(bool)Is) return null;
			string Folder, File_, Options_;
			return ErrorHandler.Succeeded(Solution.GetSolutionInfo(out Folder, out File_, out Options_)) && Folder != null ? Folder : "";
		}

		// FASTBuild builds solutions. CMake makes one from what is in such a folder.
		void TellAboutFolder(string Folder)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			OpenPane();
			// Neither a backslash before a quote nor one at the end of C:\.
			Folder = Folder.Replace('\\', '/').TrimEnd('/') + "/";
			if (Folder.Length > 1 && File.Exists(Folder + "CMakeLists.txt"))
			{
				string Version = Dte.Version.Split('.')[0];
				string Generator = Version == "17" ? " -G \"Visual Studio 17 2022\"" : Version == "18" ? " -G \"Visual Studio 18 2026\"" : "";
				Print("FASTBuild needs a solution, and this is a folder. CMake can make one from it. Type this in View > Terminal:");
				Print("");
				Print("    cmake -S \"" + Folder + "\" -B \"" + Folder + "build-vs\"" + Generator);
				Print("");
				Print("Then open the solution in build-vs and build there.");
			}
			else Print("FASTBuild needs a solution, and this is a folder. Open a solution (.sln or .slnx) and build again.");
			Dte.ToolWindows.OutputWindow.Parent.Activate();
		}

		static bool IsCpp(Project P)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			try { return P != null && P.FullName.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase); }
			catch (Exception E) when (E is NotImplementedException || E is COMException) { return false; } // Unloaded, or not a real project.
		}

		Project SelectedProject()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			try
			{
				var Selected = Dte.ActiveSolutionProjects as Array;
				Project P = Selected == null || Selected.Length == 0 ? null : (Project)Selected.GetValue(0);
				return IsCpp(P) ? P : null;
			}
			catch (COMException) { return null; }
		}

		MonitorWindow ShowMonitor(bool Activate)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			var W = (MonitorWindow)FindToolWindow(typeof(MonitorWindow), 0, true);
			var Frame = (IVsWindowFrame)W.Frame;
			ErrorHandler.ThrowOnFailure(Activate ? Frame.Show() : Frame.ShowNoActivate());
			return W;
		}

		internal void Attach(MonitorView V)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			V.Stage = Stage;
			V.CancelButton.Click += (S, E) => Cancel();
			V.CancelButton.IsEnabled = Building;
			V.Notice = Told;
			V.Alone = Alone;
		}

		// The window shows at once that a build begins or ends.
		void ShowStage()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			var W = (MonitorWindow)FindToolWindow(typeof(MonitorWindow), 0, false);
			if (W == null) return;
			W.View.CancelButton.IsEnabled = Building;
			W.View.Refresh();
		}

		string Told = "", Alone = "";

		// One line over the timeline. Null starts over.
		void Tell(string Text)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Told = string.IsNullOrEmpty(Text) ? "" : Told.Length > 0 ? Told + "\n" + Text : Text;
			var W = (MonitorWindow)FindToolWindow(typeof(MonitorWindow), 0, false);
			if (W != null) W.View.Notice = Told;
		}

		void TellAlone(string Text)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Alone = Text;
			var W = (MonitorWindow)FindToolWindow(typeof(MonitorWindow), 0, false);
			if (W != null) W.View.Alone = Alone;
		}

		void Cancel()
		{
			if (Runner.Cancel()) Stage.Cancel();
		}

		void Print(string Line)
		{
#pragma warning disable VSTHRD010 // This one method is for any thread.
			RawPane.OutputStringThreadSafe(Line + "\r\n");
#pragma warning restore VSTHRD010
		}

		void OpenPane()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Guid Id = CommandSet;
			var Window = (IVsOutputWindow)GetService(typeof(SVsOutputWindow));
			if (RawPane == null)
			{
				Window.CreatePane(ref Id, "FASTBuild", 1, 0);
				ErrorHandler.ThrowOnFailure(Window.GetPane(ref Id, out RawPane));
			}
			RawPane.Clear();
			RawPane.Activate();
		}

		void Build(string Project, Action Then)
		{
			JoinableTaskFactory.RunAsync(() => BuildAsync(Project, Then)).FileAndForget("msfastbuild/build");
		}

		async Task BuildAsync(string Project, Action Then)
		{
			await JoinableTaskFactory.SwitchToMainThreadAsync();
			if (!CanBuild()) return;
			string Folder = OpenFolder();
			if (Folder != null) { TellAboutFolder(Folder); return; }
			bool Pass = true;
			var Found = new Dictionary<string, Diagnostic>();
			Building = true;
			Stage.Begin();
			try
			{
				ShowStage();
				Tell(null);
				TellAlone("");
				OpenPane();
				Errors.Tasks.Clear();
				var Status = (IVsStatusbar)await GetServiceAsync(typeof(SVsStatusbar));
				var Set = (Options)GetDialogPage(typeof(Options));
				if (Dte.Commands.Item("File.SaveAll").IsAvailable) Dte.ExecuteCommand("File.SaveAll");
				if (Set.ShowWindow) ShowMonitor(false);

				var Config = (SolutionConfiguration2)Dte.Solution.SolutionBuild.ActiveConfiguration;
				if (Config == null) throw new InvalidOperationException("the solution has no configuration to build.");
				var R = new BuildRequest { Solution = Dte.Solution.FullName, Project = Project, Configuration = Config.Name, Platform = Config.PlatformName, VisualStudio = InstallDirectory() };
				string Where = R.Solution + "|" + R.Configuration + "|" + R.Platform;
				Set.Apply(R, Path.Combine(ToolDirectory, "FBuild.exe"));
				Print("Building " + (Project.Length > 0 ? Path.GetFileNameWithoutExtension(Project) : Path.GetFileNameWithoutExtension(R.Solution)) + ", " + R.Configuration + "|" + R.Platform);
				Status.SetText("Building with FASTBuild");
				Stopwatch Time = Stopwatch.StartNew();
				int Code = await Runner.RunAsync(Path.Combine(ToolDirectory, "msfastbuild.exe"), R, Line =>
				{
					Print(Line);
					Stage.Read(Line);
					string Broken = BrokenMachine.Parse(Line);
					if (Broken != null)
					{
						// What it said about the code is not true, or is said again.
						lock (Found) foreach (string Key in Found.Where(f => f.Value.IsError).Select(f => f.Key).ToList()) Found.Remove(Key);
						JoinableTaskFactory.RunAsync(async () => { await JoinableTaskFactory.SwitchToMainThreadAsync(); Tell(Broken); }).FileAndForget("msfastbuild/machine");
					}
					string Nobody = NoMachine.Parse(Line);
					if (Nobody != null) JoinableTaskFactory.RunAsync(async () => { await JoinableTaskFactory.SwitchToMainThreadAsync(); TellAlone(Nobody); }).FileAndForget("msfastbuild/machine");
					Diagnostic D = Diagnostic.Parse(Line);
					if (D != null) lock (Found) if (!Found.ContainsKey(D.Key) || Found[D.Key].Project.Length == 0) Found[D.Key] = D;
				});
				await JoinableTaskFactory.SwitchToMainThreadAsync();

				string Took = " after " + Timeline.TimeText(Time.Elapsed.TotalSeconds);
				bool Wrong = Code != 0 && Found.Values.Any(d => d.IsError);
				string Result = Code == 0 ? "FASTBuild is done" + Took : Code == BuildRunner.CancelledExitCode ? "Cancelled" + Took : Wrong ? "Build failed" + Took : "msfastbuild ended with " + Code + Took + ". Visual Studio builds now";
				Print("");
				Print(Result + ".");
				Status.SetText(Result);
				Stage.End(Result);
				// Errors in the code were found by the compiler Visual Studio would use, so there is no point in asking again.
				Pass = Code != BuildRunner.CancelledExitCode && !Wrong;
				// What FASTBuild could not build and MSBuild then could is no error.
				ShowErrors(Found.Values.Where(d => Code != 0 || !d.IsError), Wrong);
				var Now = Dte.Solution.IsOpen ? (SolutionConfiguration2)Dte.Solution.SolutionBuild.ActiveConfiguration : null;
				if (Now == null || Dte.Solution.FullName + "|" + Now.Name + "|" + Now.PlatformName != Where) Pass = false;
			}
			catch (Exception E) when (!ErrorHandler.IsCriticalException(E))
			{
				await JoinableTaskFactory.SwitchToMainThreadAsync();
				Stage.End("FASTBuild could not be used, so Visual Studio builds alone");
				if (RawPane != null) Print("FASTBuild could not be used, so Visual Studio builds alone: " + E.Message);
				ActivityLog.LogError("msfastbuild", E.ToString());
			}
			finally
			{
				Building = false;
				Stage.End("The build stopped"); // Only when nothing above said how.
				ShowStage();
			}
			if (!Pass) return;
			OwnBuild = true;
			Then();
		}

		string InstallDirectory()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			// ...\Common7\IDE\devenv.exe
			return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Dte.FullName), "..", ".."));
		}

		void BuildInVisualStudio()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Dte.Solution.SolutionBuild.Build(false);
		}

		void BuildInVisualStudio(Project P)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			var Config = (SolutionConfiguration2)Dte.Solution.SolutionBuild.ActiveConfiguration;
			Dte.Solution.SolutionBuild.BuildProject(Config.Name + "|" + Config.PlatformName, P.UniqueName, false);
		}

		void ShowErrors(IEnumerable<Diagnostic> Found, bool Show)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			var Solution = (IVsSolution)GetService(typeof(SVsSolution));
			Errors.SuspendRefresh();
			foreach (Diagnostic D in Found)
			{
				IVsHierarchy Hierarchy = null;
				if (D.Project.Length > 0) Solution.GetProjectOfUniqueName(D.Project, out Hierarchy);
				var T = new ErrorTask
				{
					Category = TaskCategory.BuildCompile, ErrorCategory = D.IsError ? TaskErrorCategory.Error : TaskErrorCategory.Warning,
					Document = D.File, Line = D.Line - 1, Column = Math.Max(0, D.Column - 1), Text = D.Code + ": " + D.Text, HierarchyItem = Hierarchy
				};
				T.Navigate += (S, E) =>
				{
					if (!File.Exists(T.Document)) return;
					T.Line++; // Navigate counts from one, the list from zero.
					Errors.Navigate(T, VSConstants.LOGVIEWID_Code);
					T.Line--;
				};
				Errors.Tasks.Add(T);
			}
			Errors.ResumeRefresh();
			if (Show) Errors.Show();
		}

		// Visual Studio's commands come through here first. Not the package itself: that answers for its own commands.
		sealed class First : IOleCommandTarget
		{
			public FastBuildPackage Package;

			int IOleCommandTarget.QueryStatus(ref Guid Group, uint Count, OLECMD[] List, IntPtr Text)
			{
				return (int)Microsoft.VisualStudio.OLE.Interop.Constants.OLECMDERR_E_NOTSUPPORTED;
			}

			int IOleCommandTarget.Exec(ref Guid Group, uint Id, uint Option, IntPtr In, IntPtr Out)
			{
				ThreadHelper.ThrowIfNotOnUIThread();
				return Package.Intercept(Group, Id);
			}
		}

		int Intercept(Guid Group, uint Id)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			const int NotMine = (int)Microsoft.VisualStudio.OLE.Interop.Constants.OLECMDERR_E_NOTSUPPORTED;
			if (Group != VSConstants.GUID_VSStandardCommandSet97) return NotMine;
			bool One = Id == (uint)VSConstants.VSStd97CmdID.BuildSel || Id == (uint)VSConstants.VSStd97CmdID.BuildCtx;
			bool Mine = One || Id == (uint)VSConstants.VSStd97CmdID.BuildSln || Id == (uint)VSConstants.VSStd97CmdID.Start || Id == (uint)VSConstants.VSStd97CmdID.StartNoDebug
				|| Id == (uint)VSConstants.VSStd97CmdID.StepInto || Id == (uint)VSConstants.VSStd97CmdID.StepOver;
			bool Other = Id == (uint)VSConstants.VSStd97CmdID.RebuildSln || Id == (uint)VSConstants.VSStd97CmdID.RebuildSel || Id == (uint)VSConstants.VSStd97CmdID.RebuildCtx
				|| Id == (uint)VSConstants.VSStd97CmdID.CleanSln || Id == (uint)VSConstants.VSStd97CmdID.CleanSel || Id == (uint)VSConstants.VSStd97CmdID.CleanCtx;
			// Two builds at once would write the same files.
			if (Building && (Mine || Other)) return VSConstants.S_OK;
			if (!Mine) return NotMine;
			var This = new KeyValuePair<Guid, uint>(Group, Id);
			bool Back = PassOn.Equals(This);
			PassOn = null;
			if (Back || !((Options)GetDialogPage(typeof(Options))).BeforeVisualStudio) return NotMine;
			if (!CanBuild() || OpenFolder() != null) return NotMine;

			string Project = "";
			if (One)
			{
				Project P = SelectedProject();
				if (P == null) return NotMine;
				Project = P.FullName;
			}
			else if (!UIContext.FromUIContextGuid(new Guid(CppSolution)).IsActive) return NotMine;
			Build(Project, () =>
			{
				ThreadHelper.ThrowIfNotOnUIThread();
				PassOn = This;
				Guid Group_ = This.Key;
				object Nothing = null;
				((IVsUIShell)GetService(typeof(SVsUIShell))).PostExecCommand(ref Group_, This.Value, (uint)OLECMDEXECOPT.OLECMDEXECOPT_DODEFAULT, ref Nothing);
			});
			return VSConstants.S_OK;
		}
	}
}
