// MonitorWindow.cs - the FASTBuild window. What it shows is in MonitorView.cs.
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace msfastbuild.Extension
{
	[Guid("30831b08-1c32-4242-8fa6-5257e7b08d7b")]
	public sealed class MonitorWindow : ToolWindowPane
	{
		public readonly MonitorView View = new MonitorView();

		public MonitorWindow() : base(null)
		{
			Caption = "FASTBuild";
			BitmapImageMoniker = KnownMonikers.GanttChart;
			View.Paint(EnvironmentColors.ToolWindowBackgroundBrushKey, EnvironmentColors.ToolWindowTextBrushKey, EnvironmentColors.ToolWindowBorderBrushKey, VsResourceKeys.ButtonStyleKey);
			Content = View;
		}

		// Visual Studio opens it by itself too, when it was open the last time.
		public override void OnToolWindowCreated()
		{
			base.OnToolWindowCreated();
			ThreadHelper.ThrowIfNotOnUIThread();
			((FastBuildPackage)Package).Attach(View);
		}
	}
}
