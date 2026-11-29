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
        internal WindowsTrayHover WindowsHover { get; private set; }
        // The isolated self-test can feed desktop coordinates without moving the user's mouse.
        internal CursorPoint? TestCursor { get; set; }
        internal TrayRect? TestTrayRectangle { get; set; }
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
            if (OperatingSystem.IsWindows())
            {
                WindowsHover = new WindowsTrayHover(() => DismissPreview(true), OpenWindowsTrayMenu,
                    Program.Options.SelfTestDir == null ? null : () => TestTrayRectangle);
                if (!Program.Options.UpdateProbe && Environment.GetEnvironmentVariable("LIMITS_ISOLATED_DESKTOP") != "1")
                    StartTrayPromotion();
            }
            hoverTimer.Tick += CheckTrayHover;
            hoverTimer.Start();
        }

        DispatcherTimer promotionTimer;

        void StartTrayPromotion()
        {
            if (!OperatingSystem.IsWindows() || WindowsTrayPromotion.TryPromote()) return;
            int attempts = 0;
            promotionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            promotionTimer.Tick += (_, _) =>
            {
                if (!OperatingSystem.IsWindows() || WindowsTrayPromotion.TryPromote()) promotionTimer.Stop();
                else if (++attempts >= 20)
                {
                    promotionTimer.Stop();
                    Controller.Log.Write("Explorer: не удалось закрепить значок приложения.");
                }
            };
            promotionTimer.Start();
        }

        void StopTrayHover()
        {
            promotionTimer?.Stop();
            WindowsHover?.Dispose();
            hoverTimer.Stop();
            hoverTimer.Tick -= CheckTrayHover;
            previewCard?.Close();
        }

        void CheckTrayHover(object sender, EventArgs e)
        {
            if (settings != null || trayMenuOpen) return;
            TrayRect icon;
            CursorPoint cursor;
            if (TestCursor is { } testPoint && WindowsHover != null)
            {
                cursor = testPoint;
                icon = WindowsHover.IconAt(cursor);
            }
            else if (!(OperatingSystem.IsMacOS() ? MacTrayHover.TrySample(out icon, out cursor)
                : WindowsHover.TrySample(out icon, out cursor))) return;

            bool onIcon = !icon.IsEmpty && icon.Contains(cursor);
            if (!onIcon) suppressHover = false;
            long now = Environment.TickCount64;
            if (previewCard?.IsVisible != true)
            {
                if (!onIcon || suppressHover) { overIconSince = null; return; }
                overIconSince ??= now;
                if (now - overIconSince.Value >= 270) ShowPreview(icon);
                return;
            }

            if (!icon.IsEmpty && icon != previewAnchor)
            {
                previewAnchor = icon;
                PlacePreview();
            }
            if (onIcon || PreviewContains(cursor) || previewMenuOpen || previewCard.HasOpenInteraction)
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

        internal void ShowPreview(TrayRect icon)
        {
            previewAnchor = icon;
            outsideSince = null;
            var services = VisibleServices();
            if (previewCard == null)
            {
                previewState = new StateStore(State);
                previewHeader = new WidgetHeader(preview: true);
                previewCard = new CardWindow(previewState, services, previewHeader, trayPreview: true)
                {
                    Title = "Лимиты нейросетей — быстрый просмотр",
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
            double scale = Placement.TrayScale(OperatingSystem.IsWindows(), screen.Scaling);
            previewCard.MaxHeight = Math.Max(100, work.Height / scale - 6);
            previewCard.Measure(new Size(previewCard.Width, previewCard.MaxHeight));
            var target = Placement.Preview(new Core.Rect(work.X, work.Y, work.Width, work.Height),
                new Core.Rect(previewAnchor.X, previewAnchor.Y, previewAnchor.Width, previewAnchor.Height),
                previewCard.Width, previewCard.DesiredSize.Height, scale);
            previewCard.Position = new PixelPoint(target.X, target.Y);
        }
    }
}
