using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Platform;
using CursorPoint = System.Drawing.Point;
using TrayRect = System.Drawing.Rectangle;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class App
    {
        readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
        StateStore previewState;
        CardWindow previewCard;
        WidgetHeader previewHeader;
        TrayRect previewAnchor;
        bool trayMenuOpen, previewMenuOpen, suppressHover;
        long? overIconSince, outsideSince;

        internal CardWindow VisiblePreview => previewCard?.IsVisible == true ? previewCard : null;

        internal bool CheckPreviewIndependence()
        {
            var screen = Card.Screens.Primary;
            if (screen == null) return false;
            var anchor = new TrayRect(screen.WorkingArea.X + 40, screen.WorkingArea.Y, 24, 24);
            var position = Card.Position;
            bool visible = Card.IsVisible, hidden = State.Hidden;
            var provider = State.SelectedProvider;
            ShowPreview(anchor);
            bool independent = previewCard.IsVisible && previewCard.TryGetPlatformHandle()?.Handle != Card.TryGetPlatformHandle()?.Handle;
            DismissPreview(true);
            return independent && !previewCard.IsVisible && Card.IsVisible == visible && Card.Position == position &&
                State.Hidden == hidden && State.SelectedProvider == provider;
        }

        void StartTrayHover()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return;
            hoverTimer.Tick += CheckTrayHover;
            hoverTimer.Start();
        }

        void StopTrayHover()
        {
            hoverTimer.Stop();
            hoverTimer.Tick -= CheckTrayHover;
            previewCard?.Close();
        }

        void CheckTrayHover(object sender, EventArgs e)
        {
            if (settings != null || trayMenuOpen) return;
            bool sampled = OperatingSystem.IsMacOS()
                ? MacTrayHover.TrySample(out TrayRect icon, out CursorPoint cursor)
                : WindowsTrayHover.TrySample(out icon, out cursor);
            bool onIcon = sampled && icon.Contains(cursor);
            if (!onIcon) suppressHover = false;
            long now = Environment.TickCount64;
            if (previewCard?.IsVisible != true)
            {
                if (!onIcon || suppressHover) { overIconSince = null; return; }
                overIconSince ??= now;
                if (now - overIconSince.Value >= 270) ShowPreview(icon);
                return;
            }

            if (sampled && !icon.IsEmpty && icon != previewAnchor)
            {
                previewAnchor = icon;
                PlacePreview();
            }
            if (onIcon || (sampled && PreviewContains(cursor)) || previewMenuOpen || previewCard.HasOpenInteraction)
            {
                outsideSince = null;
                return;
            }
            outsideSince ??= now;
            if (now - outsideSince.Value >= 600) DismissPreview(false);
        }

        bool PreviewContains(CursorPoint p)
        {
            var window = previewCard;
            double scale = window.DesktopScaling;
            return new PixelRect(window.Position, new PixelSize((int)Math.Ceiling(window.Bounds.Width * scale),
                (int)Math.Ceiling(window.Bounds.Height * scale))).Contains(new PixelPoint(p.X, p.Y));
        }

        void DismissPreview(bool suppress)
        {
            overIconSince = outsideSince = null;
            suppressHover = suppress;
            previewMenuOpen = false;
            if (previewCard?.IsVisible == true) previewCard.Hide();
        }

        void ShowPreview(TrayRect icon)
        {
            previewAnchor = icon;
            outsideSince = null;
            var services = VisibleServices();
            if (previewCard == null)
            {
                previewState = new StateStore(State);
                previewHeader = new WidgetHeader(preview: true);
                previewCard = new CardWindow(previewState, services, previewHeader)
                {
                    Title = "Лимиты нейросетей — быстрый просмотр", IsTrayPreview = true,
                    Topmost = true, ShowActivated = false
                };
                ConnectCard(previewCard, previewHeader, previewState);
                previewHeader.HideRequested += () => DismissPreview(true);
                previewCard.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Escape && !e.Handled) { DismissPreview(true); e.Handled = true; }
                };
                previewCard.SizeChanged += (_, _) => { if (previewCard.IsVisible) PlacePreview(); };
            }
            UpdatePreviewProviders(services);
            ApplyPreviewAppearance(ActualThemeVariant == ThemeVariant.Dark);
            previewHeader.SetRefreshState(Controller.IsRefreshing, lastAttempt);
            PlacePreview();
            previewCard.Show();
            PlacePreview();
        }

        void UpdatePreviewProviders(IReadOnlyList<ServiceConfig> services)
        {
            previewState.CopyPreviewAppearance(State);
            previewCard.SetProviders(services);
            foreach (var service in services)
                if (Controller.Last(service.Id) is { } observation) previewCard.Render(observation);
        }

        void ApplyPreviewAppearance(bool dark)
        {
            previewState.CopyPreviewAppearance(State);
            previewHeader.ApplyPalette(dark, State.Theme, true, State.BackgroundOpacity);
            previewCard.ApplyAppearance(dark);
        }

        void PlacePreview()
        {
            int cx = previewAnchor.Left + previewAnchor.Width / 2;
            int cy = previewAnchor.Top + previewAnchor.Height / 2;
            var screen = previewCard.Screens.ScreenFromPoint(new PixelPoint(cx, cy)) ?? previewCard.Screens.Primary;
            if (screen == null) return;
            var work = screen.WorkingArea;
            // Avalonia desktop coordinates are points on macOS and physical pixels on Windows.
            double scale = OperatingSystem.IsWindows() ? screen.Scaling : 1;
            previewCard.MaxHeight = Math.Max(100, work.Height / scale - 6);
            previewCard.Measure(new Size(previewCard.Width, previewCard.MaxHeight));
            int width = (int)Math.Ceiling(previewCard.Width * scale);
            int height = (int)Math.Ceiling(previewCard.DesiredSize.Height * scale);
            int gap = (int)Math.Ceiling(3 * scale);
            int left = Math.Abs(cx - work.X), right = Math.Abs(cx - work.Right);
            int top = Math.Abs(cy - work.Y), bottom = Math.Abs(cy - work.Bottom);
            int x = cx - width / 2, y = cy - height / 2;
            if (Math.Min(left, right) < Math.Min(top, bottom))
                x = left < right ? previewAnchor.Right + gap : previewAnchor.Left - width - gap;
            else
                y = top < bottom ? previewAnchor.Bottom + gap : previewAnchor.Top - height - gap;
            previewCard.Position = new PixelPoint(Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width)),
                Math.Clamp(y, work.Y, Math.Max(work.Y, work.Bottom - height)));
        }
    }
}
