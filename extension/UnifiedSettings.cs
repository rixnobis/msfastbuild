// UnifiedSettings.cs - the options where Visual Studio 2026 keeps them: registration.json describes them, and this reads and
// writes them. Visual Studio 2022, and 2026 with the old Options dialog, use the page in Options.cs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Utilities.UnifiedSettings;

namespace msfastbuild.Extension
{
	// What ProvideSettingsManifest and IsInUnifiedSettings write. Those came with 17.14, and an older Visual Studio couldn't load them.
	[AttributeUsage(AttributeTargets.Class)]
	public sealed class ProvideUnifiedSettingsAttribute : RegistrationAttribute
	{
		readonly string Page;
		public ProvideUnifiedSettingsAttribute(string Page) { this.Page = Page; }

		public override void Register(RegistrationContext Context)
		{
			using (Key K = Context.CreateKey(@"SettingsManifests\" + Context.ComponentType.GUID.ToString("B").ToUpperInvariant()))
			{
				K.SetValue("", Context.ComponentType.FullName);
				K.SetValue("ManifestPath", Path.Combine(Context.ComponentPath, "registration.json"));
				// It is read again when this changes.
				K.SetValue("CacheTag", DateTimeOffset.UtcNow.Ticks);
			}
			using (Key K = Context.CreateKey(@"ToolsOptionsPages\" + Page))
				K.SetValue("IsInUnifiedSettings", 1);
		}

		public override void Unregister(RegistrationContext Context) { }
	}

	static class UnifiedSettings
	{
		const string Prefix = "msfastbuild.general.";

		[Guid("e3684f31-344e-42ea-9047-b620fdc7ac25")]
		interface SVsUnifiedSettingsManager { }

		// These never throw for a Visual Studio without them.
		public static bool Read(string Name, Type Kind, out object Value)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			object Found = null;
			bool Good = Try(() => Read_(Name, Kind, out Found));
			Value = Found;
			return Good;
		}

		public static bool Write(IDictionary<string, object> Values, string Why)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			return Try(() => Write_(Values, Why));
		}

		public static void Watch(Action Changed)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Try(() => Watch_(Changed));
		}

		static bool Try(Func<bool> Do)
		{
			try { return Do(); }
			catch (Exception E) when (E is TypeLoadException || E is MissingMethodException || E is FileNotFoundException) { return false; }
		}

		static readonly Guid Source = Guid.NewGuid();
		static object Subscription;

		[MethodImpl(MethodImplOptions.NoInlining)]
		static ISettingsManager Manager()
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			return Package.GetGlobalService(typeof(SVsUnifiedSettingsManager)) as ISettingsManager;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		static bool Read_(string Name, Type Kind, out object Value)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			Value = null;
			ISettingsManager M = Manager();
			if (M == null) return false;
			SettingRetrieval<object> R = M.GetReader().GetValue(Prefix + Name, Kind);
			Value = R.Value;
			return R.Outcome == SettingRetrievalOutcome.Success && Value != null;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		static bool Write_(IDictionary<string, object> Values, string Why)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			ISettingsManager M = Manager();
			if (M == null) return false;
			ISettingsWriter W = M.GetWriter("FASTBuild", Source);
			foreach (var V in Values)
			{
				SettingChangeResult R = V.Value is bool ? W.EnqueueChange(Prefix + V.Key, (bool)V.Value) : W.EnqueueChange(Prefix + V.Key, (string)V.Value);
				// It has no name in 17.14, but means that the value was there already.
				if (R.Outcome != SettingChangeOutcome.PendingCommit && R.Outcome.ToString() != "NoOp" && (int)R.Outcome <= (int)SettingChangeOutcome.NotSupportedInClassicMode) return false;
			}
			SettingCommitOutcome C = W.RequestCommit(Why).Outcome;
			return C == SettingCommitOutcome.Success || C == SettingCommitOutcome.NoChangesQueued;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		static bool Watch_(Action Changed)
		{
			ThreadHelper.ThrowIfNotOnUIThread();
			ISettingsManager M = Manager();
			if (M == null) return false;
			Subscription = M.GetReader().SubscribeToChanges(U => { if (U.EventSource != Source) Changed(); }, Prefix + "*");
			return true;
		}
	}
}
