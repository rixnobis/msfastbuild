// Timeline.cs - draws a BuildLog: time from left to right, one row for each job that runs at the same time on a worker.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace msfastbuild.Extension
{
	public sealed class Timeline : FrameworkElement
	{
		const double Row = 18, Gap = 10, Ruler = 20, Names = 110, MaxScale = 400;

		public static readonly DependencyProperty TextProperty = Brush_("Text", Brushes.Black);
		public static readonly DependencyProperty LineProperty = Brush_("Line", Brushes.LightGray);
		public static readonly DependencyProperty BackProperty = Brush_("Back", Brushes.White);
		public Brush Text { get { return (Brush)GetValue(TextProperty); } set { SetValue(TextProperty, value); } }
		public Brush Line { get { return (Brush)GetValue(LineProperty); } set { SetValue(LineProperty, value); } }
		public Brush Back { get { return (Brush)GetValue(BackProperty); } set { SetValue(BackProperty, value); } }

		static DependencyProperty Brush_(string Name, Brush Value)
		{
			return DependencyProperty.Register(Name, typeof(Brush), typeof(Timeline), new FrameworkPropertyMetadata(Value, FrameworkPropertyMetadataOptions.AffectsRender));
		}

		// White text is readable on all of them, on a dark and on a light background.
		static readonly Dictionary<JobState, Brush> Colors_ = new Dictionary<JobState, Brush>
		{
			{ JobState.Running, Fill(0x2B, 0x7C, 0xD3) }, { JobState.Built, Fill(0x2E, 0x7D, 0x32) }, { JobState.Cached, Fill(0x6A, 0x3F, 0xA0) }, { JobState.Prepared, Fill(0x4F, 0x5B, 0x66) },
			{ JobState.Failed, Fill(0xC6, 0x28, 0x28) }, { JobState.Lost, Fill(0xB2, 0x5E, 0x00) }, { JobState.Stopped, Fill(0x75, 0x75, 0x75) }
		};
		static readonly Typeface Face = new Typeface("Segoe UI");

		static Brush Fill(byte R, byte G, byte B)
		{
			var Result = new SolidColorBrush(Color.FromRgb(R, G, B));
			Result.Freeze();
			return Result;
		}

		public static Brush ColorOf(JobState State)
		{
			return Colors_[State];
		}

		public static string Describe(JobState State)
		{
			switch (State)
			{
				case JobState.Running: return "running";
				case JobState.Built: return "built";
				case JobState.Cached: return "from the cache";
				case JobState.Prepared: return "prepared for a worker";
				case JobState.Failed: return "failed";
				case JobState.Lost: return "lost, the worker didn't answer";
				default: return "stopped";
			}
		}

		BuildLog Log_;
		double Scale; // Pixels for a second. 0: the whole build fits.
		double Left, Top; // Scrolled by, in pixels.
		Point DragFrom;
		bool Dragging, Dragged;
		Job Chosen_;
		public readonly ScrollBar Across = new ScrollBar { Orientation = Orientation.Horizontal, Visibility = Visibility.Hidden }, Down = new ScrollBar { Orientation = Orientation.Vertical, Visibility = Visibility.Hidden };

		public event Action<Job> ChosenChanged;

		public Timeline()
		{
			ClipToBounds = true;
			Focusable = true;
			ToolTipService.SetInitialShowDelay(this, 300);
			ToolTipService.SetBetweenShowDelay(this, 0);
			Across.Scroll += (S, E) => { Left = E.NewValue; InvalidateVisual(); };
			Down.Scroll += (S, E) => { Top = E.NewValue; InvalidateVisual(); };
		}

		public BuildLog Log
		{
			get { return Log_; }
			set
			{
				if (Log_ == value) return;
				Log_ = value;
				Across.Visibility = Down.Visibility = Visibility.Hidden;
				InvalidateVisual();
			}
		}

		public Job Chosen
		{
			get { return Chosen_; }
			set
			{
				if (Chosen_ == value) return;
				Chosen_ = value;
				InvalidateVisual();
				if (ChosenChanged != null) ChosenChanged(value);
			}
		}

		public void Fit()
		{
			Scale = 0;
			Left = 0;
			InvalidateVisual();
		}

		double AreaWidth { get { return Math.Max(1, ActualWidth - Names); } }
		double AreaHeight { get { return Math.Max(1, ActualHeight - Ruler); } }
		double FitScale { get { return Math.Min(MaxScale, (AreaWidth - 8) / Math.Max(1, Log_.Length)); } }
		double CurrentScale { get { return Scale > 0 ? Scale : FitScale; } }

		static double Limit(double Value, double Max)
		{
			return Math.Max(0, Math.Min(Value, Max));
		}

		static void SetBar(ScrollBar Bar, double Value, double Seen, double All)
		{
			Bar.Maximum = Math.Max(0, All - Seen);
			Bar.ViewportSize = Bar.LargeChange = Seen;
			Bar.SmallChange = 3 * Row;
			Bar.Value = Value;
			Bar.Visibility = All > Seen + 0.5 ? Visibility.Visible : Visibility.Hidden;
		}

		protected override void OnRender(DrawingContext C)
		{
			C.DrawRectangle(Back, null, new Rect(0, 0, ActualWidth, ActualHeight));
			if (Log_ == null || Log_.Workers.Count == 0 || ActualWidth <= Names) return;

			double PerSecond = CurrentScale, Width = Log_.Length * PerSecond + 8, Height = Log_.Workers.Sum(w => w.Lanes.Count * Row + Gap) + Gap;
			Left = Limit(Left, Width - AreaWidth);
			Top = Limit(Top, Height - AreaHeight);
			SetBar(Across, Left, AreaWidth, Width);
			SetBar(Down, Top, AreaHeight, Height);
			double Dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
			var Thin = new Pen(Line, 1);

			double Step = StepOf(80 / PerSecond);
			for (double T = Math.Floor(Left / PerSecond / Step) * Step; T * PerSecond < Left + AreaWidth; T += Step)
			{
				double X = Math.Round(Names + T * PerSecond - Left) + 0.5;
				if (X < Names) continue;
				C.DrawLine(Thin, new Point(X, Ruler - 4), new Point(X, ActualHeight));
				C.DrawText(Label(TimeText(T, Step), Text, 11, 80, Dpi), new Point(X + 3, 1));
			}

			C.PushClip(new RectangleGeometry(new Rect(0, Ruler, ActualWidth, AreaHeight)));
			double Y = Ruler + Gap - Top;
			foreach (Worker W in Log_.Workers)
			{
				double End = Y + W.Lanes.Count * Row;
				C.DrawText(Label(W.Name == BuildLog.LocalName ? "This machine" : W.Name, Text, 12, Names - 10, Dpi), new Point(6, Y));
				if (W.Lanes.Count > 1) C.DrawText(Label("up to " + W.Lanes.Count + " jobs", Text, 10, Names - 10, Dpi), new Point(6, Y + 16));
				C.PushClip(new RectangleGeometry(new Rect(Names, 0, AreaWidth, ActualHeight)));
				foreach (var Lane in W.Lanes)
				{
					if (Y + Row > Ruler && Y < ActualHeight) DrawLane(C, Lane, Y, PerSecond, Dpi);
					Y += Row;
				}
				C.Pop();
				C.DrawLine(Thin, new Point(0, Math.Round(End + Gap / 2) + 0.5), new Point(ActualWidth, Math.Round(End + Gap / 2) + 0.5));
				Y += Gap;
			}
			C.Pop();
		}

		void DrawLane(DrawingContext C, List<Job> Lane, double Y, double PerSecond, double Dpi)
		{
			double Drawn = double.MinValue;
			for (int I = FirstAt(Lane, Left / PerSecond); I < Lane.Count; I++)
			{
				Job J = Lane[I];
				double X = Names + J.Start * PerSecond - Left, End = Names + EndOf(J) * PerSecond - Left;
				if (X > ActualWidth) break;
				if (End < Drawn + 1 && J.State != JobState.Failed && J != Chosen_) continue; // Too short to be seen beside the last one.
				double Wide = Math.Max(1, End - X - (End - X > 4 ? 1 : 0));
				Drawn = X + Wide;
				X = Math.Max(X, Names - 10);
				C.DrawRectangle(ColorOf(J.State), J == Chosen_ ? new Pen(Text, 2) : null, new Rect(X, Y + 1, Math.Max(1, Drawn - X), Row - 2));
				double From = Math.Max(X, Names) + 4, Room = Math.Min(Drawn, ActualWidth) - From - 2;
				if (Room > 24) C.DrawText(Label(J.FileName, Brushes.White, 11, Room, Dpi), new Point(From, Y + 1));
			}
		}

		double EndOf(Job J)
		{
			return J.End >= 0 ? J.End : Log_.Length;
		}

		// The first job that ends after this time.
		int FirstAt(List<Job> Lane, double Time)
		{
			int Low = 0, High = Lane.Count;
			while (Low < High)
			{
				int Middle = (Low + High) / 2;
				if (EndOf(Lane[Middle]) < Time) Low = Middle + 1; else High = Middle;
			}
			return Low;
		}

		static FormattedText Label(string S, Brush Color, double Size, double Width, double Dpi)
		{
			return new FormattedText(S, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, Size, Color, Dpi) { MaxTextWidth = Math.Max(1, Width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
		}

		static double StepOf(double AtLeast)
		{
			foreach (double S in new[] { 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 1800 })
				if (S >= AtLeast) return S;
			return Math.Ceiling(AtLeast / 3600) * 3600;
		}

		public static string TimeText(double Seconds, double Step = 1)
		{
			if (Step < 1) return Seconds.ToString("0.0", CultureInfo.CurrentCulture) + " s";
			var T = TimeSpan.FromSeconds(Math.Round(Seconds));
			return T.TotalHours >= 1 ? T.ToString(@"h\:mm\:ss") : T.ToString(@"m\:ss");
		}

		public Job JobAt(Point P)
		{
			if (Log_ == null || P.X < Names || P.Y < Ruler) return null;
			double Y = Ruler + Gap - Top, Time = (P.X - Names + Left) / CurrentScale, Near = 1.5 / CurrentScale;
			foreach (Worker W in Log_.Workers)
			{
				int Lane = (int)Math.Floor((P.Y - Y) / Row);
				if (Lane >= 0 && Lane < W.Lanes.Count)
				{
					List<Job> L = W.Lanes[Lane];
					int I = FirstAt(L, Time - Near);
					return I < L.Count && L[I].Start <= Time + Near ? L[I] : null;
				}
				Y += W.Lanes.Count * Row + Gap;
			}
			return null;
		}

		// Wheel: up and down. With Shift: along the time. With Ctrl: closer and farther, around the mouse.
		protected override void OnMouseWheel(MouseWheelEventArgs E)
		{
			base.OnMouseWheel(E);
			if (Log_ == null) return;
			E.Handled = true;
			if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) Zoom(Math.Pow(1.25, E.Delta / 120.0), E.GetPosition(this).X);
			else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) Left = Math.Max(0, Left - E.Delta);
			else Top = Math.Max(0, Top - E.Delta / 120.0 * 3 * Row);
			InvalidateVisual();
		}

		public void Zoom(double Factor, double AroundX)
		{
			double At = Math.Max(0, AroundX - Names), Time = (At + Left) / CurrentScale, New = CurrentScale * Factor;
			if (New <= FitScale) { Fit(); return; }
			Scale = Math.Min(New, MaxScale);
			Left = Math.Max(0, Time * Scale - At);
			InvalidateVisual();
		}

		protected override void OnMouseLeftButtonDown(MouseButtonEventArgs E)
		{
			base.OnMouseLeftButtonDown(E);
			Focus();
			DragFrom = E.GetPosition(this);
			Dragging = CaptureMouse();
			Dragged = false;
			E.Handled = true;
		}

		protected override void OnMouseMove(MouseEventArgs E)
		{
			base.OnMouseMove(E);
			Point P = E.GetPosition(this);
			if (Dragging)
			{
				Vector By = P - DragFrom;
				if (!Dragged && By.Length < 4) return;
				Dragged = true;
				Left = Math.Max(0, Left - By.X);
				Top = Math.Max(0, Top - By.Y);
				DragFrom = P;
				InvalidateVisual();
				return;
			}
			Job J = JobAt(P);
			ToolTip = J == null ? null : J.FileName + "\n" + Describe(J.State) + ", " + (EndOf(J) - J.Start).ToString("0.0", CultureInfo.CurrentCulture) + " s";
		}

		protected override void OnMouseLeftButtonUp(MouseButtonEventArgs E)
		{
			base.OnMouseLeftButtonUp(E);
			if (!Dragging) return;
			ReleaseMouseCapture();
			if (!Dragged) Chosen = JobAt(E.GetPosition(this));
			E.Handled = true;
		}

		protected override void OnLostMouseCapture(MouseEventArgs E)
		{
			base.OnLostMouseCapture(E);
			Dragging = false;
		}
	}
}
