// Options.cs - Tools > Options > FASTBuild.
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using Microsoft.VisualStudio.Shell;

namespace msfastbuild.Extension
{
	public sealed class Options : DialogPage
	{
		[Category("Building"), DisplayName("Before Visual Studio builds"), DefaultValue(false),
		Description("Run FASTBuild first when Visual Studio is told to build a C++ solution or project, or to start it. Rebuild and Clean are left to Visual Studio.")]
		public bool BeforeVisualStudio { get; set; }

		[Category("Building"), DisplayName("Show the window"), DefaultValue(true),
		Description("Open the FASTBuild window when a build starts.")]
		public bool ShowWindow { get; set; } = true;

		[Category("Other machines"), DisplayName("Use other machines"), DefaultValue(false),
		Description("Let FASTBuild send work to its workers (-dist).")]
		public bool Distribute { get; set; }

		[Category("Other machines"), DisplayName("Shared folder"), DefaultValue(""),
		Description("The folder in which FASTBuild's workers announce themselves. When empty, the environment variable FASTBUILD_BROKERAGE_PATH counts.")]
		public string BrokeragePath { get; set; } = "";

		[Category("Cache"), DisplayName("Use a cache"), DefaultValue(false),
		Description("Keep compiled objects and take them from there next time (-cache). Files are then compiled with /Z7, except those with a precompiled header.")]
		public bool Cache { get; set; }

		[Category("Cache"), DisplayName("Cache folder"), DefaultValue(""),
		Description("Where the cache is. When empty, the environment variable FASTBUILD_CACHE_PATH counts, and without that %LOCALAPPDATA%\\msfastbuild\\cache. FASTBuild never deletes anything there by itself.")]
		public string CachePath { get; set; } = "";

		[Category("FASTBuild"), DisplayName("FBuild.exe"), DefaultValue(""),
		Description("Another FBuild.exe than the one that comes with the extension.")]
		public string FBuild { get; set; } = "";

		[Category("FASTBuild"), DisplayName("More arguments"), DefaultValue(""),
		Description("Added to the command line of FBuild.exe, for instance -j8 or -summary.")]
		public string Arguments { get; set; } = "";

		public void Apply(BuildRequest R, string Bundled)
		{
			R.FBuild = string.IsNullOrWhiteSpace(FBuild) ? Bundled : FBuild.Trim().Trim('"');
			var A = new List<string>();
			if (Distribute) A.Add("-dist");
			if (Cache) A.Add("-cache");
			if (!string.IsNullOrWhiteSpace(Arguments)) A.Add(Arguments.Trim());
			R.FBuildArguments = string.Join(" ", A);
			R.Z7 = Cache;
			if (!string.IsNullOrWhiteSpace(BrokeragePath)) R.Environment["FASTBUILD_BROKERAGE_PATH"] = BrokeragePath.Trim();
			if (!string.IsNullOrWhiteSpace(CachePath)) R.Environment["FASTBUILD_CACHE_PATH"] = CachePath.Trim();
			else if (Cache && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("FASTBUILD_CACHE_PATH")))
				R.Environment["FASTBUILD_CACHE_PATH"] = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "msfastbuild", "cache");
		}

		protected override void OnApply(PageApplyEventArgs E)
		{
			if (!string.IsNullOrWhiteSpace(FBuild) && !File.Exists(FBuild.Trim().Trim('"')))
			{
				VsShellUtilities.ShowMessageBox(Site, FBuild + " doesn't exist.", "FASTBuild", Microsoft.VisualStudio.Shell.Interop.OLEMSGICON.OLEMSGICON_WARNING, Microsoft.VisualStudio.Shell.Interop.OLEMSGBUTTON.OLEMSGBUTTON_OK, Microsoft.VisualStudio.Shell.Interop.OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
				E.ApplyBehavior = ApplyKind.CancelNoNavigate;
				return;
			}
			base.OnApply(E);
		}
	}
}
