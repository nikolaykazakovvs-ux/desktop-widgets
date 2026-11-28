using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Controls;
using DesktopWidgets.Limits.Menu;
using System.Windows.Interop;
using System.Windows.Threading;
using DrawingPoint = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace LimitsWidget
{
    sealed partial class WidgetWindow
    {
        readonly DispatcherTimer hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        DrawingPoint lastIconPoint, previewAnchor;
        bool previewMenuOpen, suppressHover;
        Window previewWindow;
        ScrollViewer previewScroll;
        ProviderTabs previewTabs;
        string previewLayout, previewSelected;
        long enteredAt, outsideAt;

        void OnTrayPointerMoved(DrawingPoint pointer)
        {
            if (previewMenuOpen) return;
            lastIconPoint = pointer;
            if (!hoverTimer.IsEnabled)
            {
                enteredAt = Stopwatch.GetTimestamp();
                hoverTimer.Start();
            }
        }

        static bool Elapsed(long now, long start, int milliseconds)
        {
            return now - start >= Stopwatch.Frequency * milliseconds / 1000;
        }

        void CheckTrayHover()
        {
            long now = Stopwatch.GetTimestamp();
            var cursor = Forms.Cursor.Position;
            // NotifyIcon сообщает MouseMove только над своим значком, но не имеет события MouseLeave.
            bool atIcon = Math.Abs(cursor.X - lastIconPoint.X) <= 2 && Math.Abs(cursor.Y - lastIconPoint.Y) <= 2;
            if (previewMenuOpen) { outsideAt = 0; return; }
            if (suppressHover)
            {
                if (!atIcon) suppressHover = false;
                if (!suppressHover) hoverTimer.Stop();
                return;
            }
            if (previewWindow == null || !previewWindow.IsVisible)
            {
                if (!atIcon) { hoverTimer.Stop(); return; }
                if (!Elapsed(now, enteredAt, 270)) return;
                previewAnchor = lastIconPoint;
                outsideAt = 0;
                if (previewWindow == null) CreatePreviewWindow();
                previewScroll.Content = BuildView(CardOrder.Apply(snaps, state.CardOrder), true);
                PositionTrayPreview();
                previewWindow.Show();
                previewWindow.UpdateLayout();
                PositionTrayPreview();
                return;
            }
            if (atIcon || previewWindow.IsMouseOver || Mouse.Captured != null || previewWindow.OwnedWindows.Cast<Window>().Any(w => w.IsVisible))
            {
                outsideAt = 0;
                return;
            }
            if (outsideAt == 0) outsideAt = now;
            else if (Elapsed(now, outsideAt, 600)) StopTrayPreview(false);
        }

        void StopTrayPreview(bool suppress)
        {
            if (previewWindow != null && previewWindow.IsVisible)
            {
                if (activityPopup != null && activityPopup.Owner == previewWindow) activityPopup.Close();
                previewWindow.Hide();
            }
            outsideAt = 0;
            hoverTimer.Stop();
            if (suppress && Math.Abs(Forms.Cursor.Position.X - lastIconPoint.X) <= 2
                && Math.Abs(Forms.Cursor.Position.Y - lastIconPoint.Y) <= 2)
            {
                suppressHover = true;
                hoverTimer.Start();
            }
            else suppressHover = false;
        }

        void CreatePreviewWindow()
        {
            previewScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            previewLayout = state.Layout;
            previewSelected = state.SelectedProvider;
            previewWindow = new Window
            {
                Title = "Лимиты — просмотр из трея", ShowInTaskbar = false, ShowActivated = false, Topmost = true,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
                SizeToContent = SizeToContent.WidthAndHeight, Background = Brushes.Transparent,
                WindowStartupLocation = WindowStartupLocation.Manual, UseLayoutRounding = true, FontFamily = CardView.UiFont, Content = previewScroll
            };
            previewWindow.SourceInitialized += (s, e) => Native.AddExStyle(new WindowInteropHelper(previewWindow).Handle, Native.WS_EX_TOOLWINDOW);
            previewWindow.SizeChanged += (s, e) => { if (previewWindow.IsVisible) PositionTrayPreview(); };
            previewWindow.MouseRightButtonUp += (s, e) => { e.Handled = true; OpenMenu(null, false); };
            previewWindow.KeyDown += (s, e) => { if (e.Key == Key.Escape) { e.Handled = true; StopTrayPreview(true); } };
            previewWindow.Closed += (s, e) => { previewWindow = null; previewTabs = null; previewScroll = null; };
        }

        void PositionTrayPreview()
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(previewWindow).EnsureHandle());
            if (source == null || source.CompositionTarget == null) return;
            var fromPixels = source.CompositionTarget.TransformFromDevice;
            var pixels = Forms.Screen.FromPoint(previewAnchor).WorkingArea;
            var work = ActivityPopup.WorkAreaToDip(new Rect(pixels.Left, pixels.Top, pixels.Width, pixels.Height), fromPixels);
            previewWindow.MaxHeight = Math.Max(1, work.Height - 8);
            var cursor = fromPixels.Transform(new Point(previewAnchor.X, previewAnchor.Y));
            var size = new Size(previewWindow.ActualWidth > 0 ? previewWindow.ActualWidth : (CardView.CardWidth + 28) * state.Scale, previewWindow.ActualHeight);
            var origin = PreviewPosition(cursor, size, work);
            previewWindow.Left = origin.X;
            previewWindow.Top = origin.Y;
        }

        internal static Point PreviewPosition(Point pointer, Size size, Rect work)
        {
            const double gap = 6;
            double left = Math.Abs(pointer.X - work.Left), right = Math.Abs(pointer.X - work.Right);
            double top = Math.Abs(pointer.Y - work.Top), bottom = Math.Abs(pointer.Y - work.Bottom);
            double x = pointer.X - size.Width / 2, y = pointer.Y - size.Height / 2;
            if (Math.Min(left, right) < Math.Min(top, bottom))
                x = left < right ? pointer.X + gap : pointer.X - size.Width - gap;
            else
                y = top < bottom ? pointer.Y + gap : pointer.Y - size.Height - gap;
            return new Point(Math.Max(work.Left, Math.Min(work.Right - size.Width, x)),
                Math.Max(work.Top, Math.Min(work.Bottom - size.Height, y)));
        }
    }
}
