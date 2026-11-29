using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Providers;
using CoreRect = DesktopWidgets.Limits.Core.Rect;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class CardWindow
    {
        const string ActivityTitle = "Активность Codex";
        const string OpenActivityLabel = "Показать подробную статистику Codex";
        static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
        static readonly Geometry TrendIcon = Geometry.Parse("M 2,3 L 2,13 14,13 M 4,10 L 7,7 9,9 14,4");
        static readonly Geometry CloseIcon = Geometry.Parse("M 3,3 L 11,11 M 11,3 L 3,11");
        static readonly Geometry ResetIcon = Geometry.Parse("M 13,5 A 5.5,5.5 0 1 0 13.4,10 M 13,2 L 13,5 10,5");
        CodexActivityWindow activityWindow;

        Control ActivityRow(CodexTokenActivity activity, DateTime now)
        {
            var week = activity?.LastWeek(Fmt.Local(now).Date);
            var (total, days) = WeekTotal(week);
            string label = ActivityTitle + " · 7 дней · " + Summary(total, days);
            if (activity?.Stale == true) label += " · устарело";

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Margin = new Thickness(0, state.Compact ? 7 : 10, 0, 0)
            };
            var icon = ActivityIcon(TrendIcon, palette.Info, 13);
            icon.Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(icon);
            Put(row, Label(label, 11.5, activity?.Stale == true ? palette.Warn : palette.Text2, trim: true), 1);
            var open = new Button
            {
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 1), Margin = new Thickness(3, 0, 0, 0),
                Content = Label("Подробнее", 10.5, palette.Info), VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(open, OpenActivityLabel);
            AutomationProperties.SetAutomationId(open, "Limits.CodexActivity");
            ToolTip.SetTip(open, OpenActivityLabel);
            open.Click += (_, _) => OpenActivityWindow();
            Put(row, open, 2);
            ToolTip.SetTip(row, label + "\n" + ActivityTimestamp(activity, now));
            return row;
        }

        void OpenActivityWindow()
        {
            if (!snapshots.TryGetValue("codex", out var snapshot)) return;
            if (activityWindow != null)
            {
                activityWindow.Activate();
                return;
            }

            var window = new CodexActivityWindow(this) { Topmost = Topmost };
            activityWindow = window;
            window.Closed += (_, _) => activityWindow = null;
            window.Update(snapshot.Activity);
            window.MoveNearOwner();
            window.Show(this);
            Dispatcher.UIThread.Post(() =>
            {
                if (!window.IsVisible) return;
                window.MoveNearOwner();
                window.Activate();
            }, DispatcherPriority.Loaded);
        }

        void RefreshActivityWindow()
        {
            if (activityWindow != null && snapshots.TryGetValue("codex", out var snapshot))
                activityWindow.Update(snapshot.Activity);
        }

        static string ActivityTimestamp(CodexTokenActivity activity, DateTime now)
        {
            if (activity == null) return "Статистика аккаунта недоступна";
            string text = activity.MeasuredAt.HasValue ? "Данные на " + Fmt.Age(activity.MeasuredAt.Value, now) : "Время наблюдения неизвестно";
            return activity.Stale ? text + " · последний запрос не удался" : text;
        }

        static (long? Total, int Days) WeekTotal(IReadOnlyList<CodexActivityDay> week)
        {
            if (week == null) return (null, 0);
            var observed = week.Where(day => day.Tokens.HasValue).Select(day => day.Tokens.Value).ToArray();
            return observed.Length == 0 ? (null, 0) : (observed.Sum(), observed.Length);
        }

        static string Summary(long? total, int days) => total.HasValue
            ? Fmt.Tokens(total.Value) + (days < 7 ? " · " + days + "/7" : "")
            : "нет данных";

        static string Count(long? count) => count?.ToString("N0", Russian) ?? "—";
        static string Streak(long? count) => count.HasValue ? Count(count) + Fmt.Nbsp + "дн." : "—";
        static string Duration(long? seconds) => seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? Fmt.Duration(seconds.Value) : "—";

        static Path ActivityIcon(Geometry data, IBrush brush, double size) => new Path
        {
            Data = data, Stroke = brush, StrokeThickness = 1.25, StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round, Width = size, Height = size, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };

        sealed class CodexActivityWindow : Window
        {
            const double PanelWidth = 326;
            const double ShadowMargin = 10;
            readonly CardWindow owner;
            readonly LayoutTransformControl view = new LayoutTransformControl();
            readonly StackPanel body = new StackPanel { Spacing = 8 };
            readonly Border surface;
            readonly Button close;
            readonly TextBlock headingText;
            bool closing;

            public CodexActivityWindow(CardWindow owner)
            {
                this.owner = owner;
                Title = ActivityTitle;
                WindowStartupLocation = WindowStartupLocation.Manual;
                WindowDecorations = WindowDecorations.None;
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
                Background = Brushes.Transparent;
                ShowInTaskbar = false;
                CanResize = false;
                SizeToContent = SizeToContent.Height;
                var panel = new StackPanel { Spacing = 8 };
                surface = new Border { Margin = new Thickness(ShadowMargin), Padding = new Thickness(14, 10, 14, 12), Child = panel };
                view.Child = surface;
                Content = view;
                if (OperatingSystem.IsWindows()) WindowsWindowRegion.Attach(this, () =>
                    (surface.TransformToVisual(this) is { } matrix ? new Avalonia.Rect(surface.Bounds.Size).TransformToAABB(matrix) : default, default));
                close = new Button
                {
                    Width = 22, Height = 22, MinWidth = 0, MinHeight = 0, Padding = new Thickness(4),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
                };
                const string closeTitle = "Закрыть статистику";
                AutomationProperties.SetName(close, closeTitle);
                ToolTip.SetTip(close, closeTitle + " (Esc)");
                close.Click += (_, _) => Close();
                var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                headingText = Label(ActivityTitle, 14, owner.palette.Text, FontWeight.SemiBold);
                heading.Children.Add(headingText);
                Put(heading, close, 1);
                panel.Children.Add(heading);
                panel.Children.Add(body);
                Opened += (_, _) => close.Focus();
                KeyDown += (_, e) =>
                {
                    if (e.Key != Key.Escape) return;
                    e.Handled = true;
                    Close();
                };
                Closing += (_, _) => closing = true;
                Deactivated += (_, _) => { if (IsVisible && !closing) Close(); };
            }

            public void Update(CodexTokenActivity activity)
            {
                if (closing) return;
                var palette = owner.palette;
                var now = DateTime.Now;
                var scale = owner.state.Scale;
                Width = (PanelWidth + 2 * ShadowMargin) * scale;
                view.LayoutTransform = new ScaleTransform(scale, scale);
                owner.StyleSurface(surface);
                body.Children.Clear();
                headingText.Foreground = palette.Text;
                close.Content = ActivityIcon(CloseIcon, palette.Text2, 12);

                if (activity == null)
                {
                    body.Children.Add(Label(ActivityTimestamp(null, now), 12, palette.Muted, wrap: true));
                    return;
                }

                var week = activity.LastWeek(now.Date);
                var (total, days) = WeekTotal(week);
                string period = "Токены за 7 дней";
                if (days > 0 && days < 7) period += " · " + days + "/7 дней";
                body.Children.Add(Metric(period, Count(total), palette, emphasize: true));
                if (week != null) body.Children.Add(WeekChart(week, palette));
                else body.Children.Add(Label("Дневная разбивка недоступна", 10.5, palette.Muted));

                body.Children.Add(Label(ActivityTimestamp(activity, now), 10.5, activity.Stale ? palette.Warn : palette.Muted, wrap: true));

                var details = new StackPanel { Spacing = 3 };
                details.Children.Add(Metric("Всего токенов", Count(activity.LifetimeTokens), palette));
                details.Children.Add(Metric("Пик за день", Count(activity.PeakDailyTokens), palette));
                details.Children.Add(Metric("Серия сейчас", Streak(activity.CurrentStreakDays), palette));
                details.Children.Add(Metric("Самая длинная серия", Streak(activity.LongestStreakDays), palette));
                details.Children.Add(Metric("Самый долгий ход", Duration(activity.LongestRunningTurnSec), palette));
                body.Children.Add(details);
                body.Children.Add(Label("Статистика аккаунта · отдельно от лимитов тарифа", 10.5, palette.Muted, wrap: true));
            }

            public void MoveNearOwner()
            {
                var (areas, primary) = owner.WorkAreas();
                if (areas.Count == 0) { Position = owner.Position; return; }
                var ownerRect = owner.PixelBounds();
                var area = areas.OrderByDescending(rect => rect.Overlap(ownerRect)).First();
                if (area.Overlap(ownerRect) == 0) area = areas[primary];
                double factor = owner.DesktopScaling;
                view.Measure(new Size(Width, double.PositiveInfinity));
                int width = (int)Math.Ceiling(Width * factor);
                int height = (int)Math.Ceiling(view.DesiredSize.Height * factor);
                int left = ownerRect.X - width + 6;
                if (left < area.X) left = ownerRect.Right - 6;
                var fitted = Placement.Fit(new CoreRect(left, ownerRect.Y, width, height), new[] { area }, 0, 5);
                Position = new PixelPoint(fitted.X, fitted.Y);
            }

            static Control Metric(string key, string value, Palette palette, bool emphasize = false)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(Label(key, 11.5, palette.Text2, wrap: true));
                var display = Label(value, emphasize ? 14 : 11.5, value == "—" ? palette.Muted : palette.Text, FontWeight.SemiBold);
                display.Margin = new Thickness(8, 0, 0, 0);
                Put(row, display, 1);
                return row;
            }

            static Control WeekChart(IReadOnlyList<CodexActivityDay> week, Palette palette)
            {
                var chart = new Grid();
                long max = week.Select(day => day.Tokens ?? 0).DefaultIfEmpty().Max();
                foreach (var day in week)
                {
                    var column = new StackPanel { Spacing = 3, Margin = new Thickness(2, 0) };
                    var plot = new Grid { Height = 42, Background = Brushes.Transparent };
                    if (!day.Tokens.HasValue)
                    {
                        var missing = Label("—", 10, palette.Muted);
                        missing.HorizontalAlignment = HorizontalAlignment.Center;
                        missing.VerticalAlignment = VerticalAlignment.Bottom;
                        plot.Children.Add(missing);
                    }
                    else
                    {
                        double height = max == 0 ? 2 : Math.Max(2, 42.0 * day.Tokens.Value / max);
                        plot.Children.Add(new Border
                        {
                            Background = day.Tokens.Value > 0 ? palette.Info : palette.Track, CornerRadius = new CornerRadius(3),
                            Height = height, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3, 0)
                        });
                    }
                    column.Children.Add(plot);
                    var caption = Label(day.Date.ToString("dd.MM", Russian), 9.5, palette.Muted);
                    caption.HorizontalAlignment = HorizontalAlignment.Center;
                    column.Children.Add(caption);
                    string description = day.Date.ToString("ddd dd.MM", Russian) + " · " +
                        (day.Tokens.HasValue ? Count(day.Tokens.Value) + " токенов" : "нет данных");
                    ToolTip.SetTip(column, description);
                    AutomationProperties.SetName(column, description);
                    chart.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                    Put(chart, column, chart.ColumnDefinitions.Count - 1);
                }
                return chart;
            }
        }
    }
}
