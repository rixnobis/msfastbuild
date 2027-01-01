// MonitorView.cs - what is in the window: a line of numbers, the Timeline, and what a chosen job printed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace msfastbuild.Extension
{
	public sealed class MonitorView : Grid
	{
		public readonly Timeline Timeline = new Timeline();
		public readonly Button CancelButton = new Button { Content = "Cancel", MinWidth = 70, IsEnabled = false };
		readonly Button AllButton = new Button { Content = "Show all", MinWidth = 70, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Fit the whole build into the window. Ctrl+wheel zooms, Shift+wheel and dragging move." };
		public string FileName = BuildLog.DefaultFile;
		readonly TextBlock Status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		readonly TextBlock NoticeText = new TextBlock { Margin = new Thickness(6, 0, 6, 4), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Bold, Visibility = Visibility.Collapsed };
		readonly ProgressBar Bar = new ProgressBar { Height = 3, Maximum = 100, BorderThickness = new Thickness(0) };
		readonly TextBox Details = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0, 1, 0, 0), MaxHeight = 220, Visibility = Visibility.Collapsed, Padding = new Thickness(6) };
		readonly DispatcherTimer Clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
		BuildLog Log;
		public Stage Stage = new Stage(); // Of the build Visual Studio started last.

		public MonitorView()
		{
			foreach (GridLength H in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
				RowDefinitions.Add(new RowDefinition { Height = H });
			ColumnDefinitions.Add(new ColumnDefinition());
			ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

			var Top = new DockPanel { Margin = new Thickness(6, 4, 6, 4) };
			AllButton.Click += (S, E) => Timeline.Fit();
			DockPanel.SetDock(AllButton, Dock.Right);
			DockPanel.SetDock(CancelButton, Dock.Right);
			UIElement Key = Legend();
			DockPanel.SetDock(Key, Dock.Right);
			foreach (UIElement U in new[] { AllButton, CancelButton, Key, Status }) Top.Children.Add(U);

			Put(Top, 0, 0, 2);
			Put(Bar, 1, 0, 2);
			Put(NoticeText, 2, 0, 2);
			Put(Timeline, 3, 0, 1);
			Put(Timeline.Down, 3, 1, 1);
			Put(Timeline.Across, 4, 0, 1);
			Put(Details, 5, 0, 2);

			Timeline.ChosenChanged += ShowDetails;
			Clock.Tick += (S, E) => Refresh();
			IsVisibleChanged += (S, E) => { if (IsVisible) { Refresh(); Clock.Start(); } else Clock.Stop(); };
		}

		// For the tests.
		public string Says { get { return Status.Text; } }
		public bool Moving { get { return Bar.Visibility == Visibility.Visible && Bar.IsIndeterminate; } }

		void Put(UIElement What, int Row, int Column, int Columns)
		{
			SetRow(What, Row);
			SetColumn(What, Column);
			SetColumnSpan(What, Columns);
			Children.Add(What);
		}

		// Something about the build that is not in FBuild's log.
		public string Notice { get { return Said; } set { Said = value; ShowNotice(); } }
		// Why no other machine helps. One can still turn up during the build.
		public string Alone { get { return Lonely; } set { Lonely = value; ShowNotice(); } }
		string Said = "", Lonely = "";

		void ShowNotice()
		{
			bool Help = Log != null && Log.Running && Log.Workers.Any(w => w.Name != BuildLog.LocalName);
			string Text = string.Join("\n", new[] { Said, Help ? "" : Lonely }.Where(s => s.Length > 0));
			if (NoticeText.Text == Text) return;
			NoticeText.Text = Text;
			NoticeText.Visibility = Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		static UIElement Legend()
		{
			var P = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
			foreach (var Entry in new[] { Tuple.Create(JobState.Running, "running"), Tuple.Create(JobState.Built, "built"), Tuple.Create(JobState.Cached, "cached"), Tuple.Create(JobState.Prepared, "prepared"), Tuple.Create(JobState.Failed, "failed") })
			{
				P.Children.Add(new Rectangle { Width = 10, Height = 10, Fill = Timeline.ColorOf(Entry.Item1), Margin = new Thickness(8, 0, 4, 0) });
				P.Children.Add(new TextBlock { Text = Entry.Item2, VerticalAlignment = VerticalAlignment.Center });
			}
			return P;
		}

		// The colours, for whoever knows the theme. Keys are resource keys, for SetResourceReference.
		public void Paint(object Back, object Text, object Line, object ButtonStyle)
		{
			foreach (Button B in new[] { CancelButton, AllButton }) B.SetResourceReference(StyleProperty, ButtonStyle);
			SetResourceReference(BackgroundProperty, Back);
			SetResourceReference(TextBlock.ForegroundProperty, Text);
			Details.SetResourceReference(Control.BackgroundProperty, Back);
			Details.SetResourceReference(Control.ForegroundProperty, Text);
			Details.SetResourceReference(Control.BorderBrushProperty, Line);
			Bar.SetResourceReference(Control.BackgroundProperty, Back);
			Timeline.SetResourceReference(Timeline.BackProperty, Back);
			Timeline.SetResourceReference(Timeline.TextProperty, Text);
			Timeline.SetResourceReference(Timeline.LineProperty, Line);
		}

		public void Refresh()
		{
			if (Log == null) Log = new BuildLog(FileName);
			bool Was = Log.Running, News = Log.Update();
			// The jobs of the build before would look like those of this one.
			BuildLog Seen = IsOf(Log, Stage) ? Log : null;
			if (Timeline.Log != Seen || News && !Was && Log.Running) Timeline.Chosen = null;
			Timeline.Log = Seen;
			if (News || Log.Running) Timeline.InvalidateVisual();
			bool Percent = Seen != null && Log.Running && Log.Workers.Count > 0 && !Stage.Cancelling;
			Bar.IsIndeterminate = Stage.Running && !Percent;
			Bar.Value = Percent ? Log.Progress : 0;
			Bar.Visibility = Stage.Running || Percent ? Visibility.Visible : Visibility.Hidden;
			Status.Text = Describe(Log, Stage);
			ShowNotice();
		}

		// Whether the log is about this build and not about one before it.
		static bool IsOf(BuildLog L, Stage S)
		{
			return !S.Known || L.Started >= S.Began;
		}

		public static string Describe(BuildLog L, Stage S)
		{
			bool Mine = IsOf(L, S), Jobs = Mine && L.Workers.Count > 0;
			string Time = Timeline.TimeText(S.Known ? S.Seconds : L.Length), Percent = L.Progress.ToString("0", CultureInfo.CurrentCulture) + " %, ";
			string Begin = S.Known && !S.Running ? S.Result
				: S.Cancelling ? S.Doing + ", " + Time
				: Mine && L.Running ? (Jobs ? "Building, " + Percent : "FASTBuild is starting, ") + Time
				: !S.Known ? (Jobs ? "Last build: " + Time : "No build yet")
				: (Mine ? "MSBuild finishes the build" : S.Doing) + ", " + Time;
			if (!Jobs) return Begin;
			var Parts = new List<string> { Begin };
			Add(Parts, L.Count(JobState.Running), "running");
			Add(Parts, L.Count(JobState.Built), "built");
			Add(Parts, L.Count(JobState.Cached), "from the cache");
			Add(Parts, L.Count(JobState.Failed), "failed");
			Add(Parts, L.Count(JobState.Stopped), "stopped");
			int Remote = L.Workers.Count(w => w.Name != BuildLog.LocalName);
			if (Remote > 0) Parts.Add(Remote == 1 ? "1 other machine" : Remote + " other machines");
			return string.Join("   ", Parts);
		}

		static void Add(List<string> Parts, int Count, string What)
		{
			if (Count > 0) Parts.Add(Count + " " + What);
		}

		void ShowDetails(Job J)
		{
			Details.Visibility = J == null ? Visibility.Collapsed : Visibility.Visible;
			if (J == null) return;
			Details.Text = J.Name + "\n" + Timeline.Describe(J.State) + " on " + (J.Worker == BuildLog.LocalName ? "this machine" : J.Worker)
				+ (J.End >= 0 ? ", " + (J.End - J.Start).ToString("0.0", CultureInfo.CurrentCulture) + " s" : "") + (J.Messages.Length > 0 ? "\n\n" + J.Messages : "");
			Details.ScrollToHome();
		}
	}
}
