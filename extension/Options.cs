// Options.cs - Tools > Options > FASTBuild.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;

namespace msfastbuild.Extension
{
	[Guid("3f5a1c86-0d4e-4b7b-9b0e-5c1b7e2d9a64")] // registration.json names it.
	public sealed class Options : DialogPage
	{
		const string Collection = "msfastbuild", Moved = "InUnifiedSettings";

		static readonly PropertyDescriptor[] Mine = TypeDescriptor.GetProperties(typeof(Options)).Cast<PropertyDescriptor>().Where(p => p.ComponentType == typeof(Options)).ToArray();
		static string Key(PropertyDescriptor P) { return char.ToLowerInvariant(P.Name[0]) + P.Name.Substring(1); }

		// Visual Studio 2026 has its own place for settings. What was set before that goes there once.
		public override void LoadSettingsFromStorage()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Loading = true;
			try { Load(); }
			finally { Loading = false; }
		}

		// Whoever sets a property of the page has it saved, all of it.
		bool Loading;

		void Load()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			base.LoadSettingsFromStorage();
			WritableSettingsStore Store = new ShellSettingsManager(ServiceProvider.GlobalProvider).GetWritableSettingsStore(SettingsScope.UserSettings);
			if (!Store.PropertyExists(Collection, Moved))
			{
				var Set = Mine.Where(p => p.ShouldSerializeValue(this)).ToDictionary(Key, p => p.GetValue(this));
				object Any;
				if (!UnifiedSettings.Read(Key(Mine[0]), Mine[0].PropertyType, out Any)) return;
				if (Set.Count > 0 && !UnifiedSettings.Write(Set, "The options of FASTBuild from before")) return;
				Store.CreateCollection(Collection);
				Store.SetBoolean(Collection, Moved, true);
			}
			foreach (PropertyDescriptor P in Mine)
			{
				object Value;
				if (UnifiedSettings.Read(Key(P), P.PropertyType, out Value)) P.SetValue(this, Value);
			}
		}

		public override void SaveSettingsToStorage()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			if (Loading) return;
			base.SaveSettingsToStorage();
			UnifiedSettings.Write(Mine.ToDictionary(Key, p => p.GetValue(this)), "The options of FASTBuild");
		}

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

		[Category("Cache"), DisplayName("Fast look-up (can miss a changed header)"), DefaultValue(false),
		Description("With the cache: FASTBuild looks through the headers itself and doesn't run the compiler for what it finds in the cache. FASTBuild calls this experimental. It can miss that a header has changed, and an old object then comes from the cache: when the header is included through a macro that has several definitions, or after a comment on the same line, or in a line continued with a backslash, or when the code only asks __has_include for it.")]
		public bool LightCache { get; set; }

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
			R.LightCache = Cache && LightCache;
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
