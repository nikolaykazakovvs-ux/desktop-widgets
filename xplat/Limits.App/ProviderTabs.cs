using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;

namespace DesktopWidgets.Limits.App
{
    sealed class ProviderTabs : Border
    {
        readonly TabStrip tabs = new()
        {
            AutoScrollToSelectedItem = true,
            ItemsPanel = new FuncTemplate<Panel>(() => new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 })
        };
        readonly ScrollViewer viewport;
        readonly Func<string, Control> logo;
        bool syncing;

        public event Action<string> Chosen;

        public ProviderTabs(Func<string, Control> logo)
        {
            this.logo = logo;
            Padding = new Thickness(5, 2);
            Styles.Add(new StyleInclude(new Uri("avares://LimitsXplat/"))
            {
                Source = new Uri("avares://LimitsXplat/ProviderTabStyles.axaml")
            });
            AutomationProperties.SetName(tabs, "Провайдеры");
            viewport = new ScrollViewer
            {
                Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Child = viewport;
            viewport.SizeChanged += (_, _) => FitTabs();
            viewport.AddHandler(PointerWheelChangedEvent, ScrollHorizontally, RoutingStrategies.Tunnel);
            tabs.AddHandler(KeyDownEvent, Navigate, RoutingStrategies.Tunnel);
            tabs.SelectionChanged += (_, _) =>
            {
                if (!syncing && tabs.SelectedItem is TabStripItem { Tag: string id }) Chosen?.Invoke(id);
            };
        }

        public void Update(IReadOnlyList<(string Id, string Name)> providers, string selected)
        {
            bool restoreFocus = tabs.IsKeyboardFocusWithin;
            syncing = true;
            try
            {
                var keep = providers.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
                for (int i = tabs.Items.Count - 1; i >= 0; i--)
                    if (!keep.Contains((string)((TabStripItem)tabs.Items[i]).Tag)) tabs.Items.RemoveAt(i);

                for (int i = 0; i < providers.Count; i++)
                {
                    var (id, name) = providers[i];
                    var tab = tabs.Items.OfType<TabStripItem>().FirstOrDefault(x => Equals(x.Tag, id));
                    if (tab == null)
                    {
                        tab = new TabStripItem
                        {
                            Tag = id, Content = logo(id), Width = 46, Height = 42, MinHeight = 0
                        };
                        tab.Classes.Add("provider");
                        AutomationProperties.SetAutomationId(tab, "Limits.Tab." + id);
                        // Choosing the already visible fallback is also an explicit choice.
                        tab.Tapped += (_, _) => Chosen?.Invoke(id);
                        tabs.Items.Insert(i, tab);
                    }
                    else if (tabs.Items.IndexOf(tab) != i)
                    {
                        tabs.Items.Remove(tab);
                        tabs.Items.Insert(i, tab);
                    }
                    AutomationProperties.SetName(tab, name);
                    ToolTip.SetTip(tab, name);
                }
                FitTabs();
                var active = tabs.Items.OfType<TabStripItem>().FirstOrDefault(x => Equals(x.Tag, selected));
                tabs.SelectedItem = active;
                if (active != null && IsVisible)
                {
                    if (restoreFocus && !active.IsKeyboardFocusWithin) active.Focus();
                    Dispatcher.UIThread.Post(() => { if (active.IsSelected && IsVisible) active.BringIntoView(); }, DispatcherPriority.Loaded);
                }
            }
            finally { syncing = false; }
        }

        void FitTabs()
        {
            int count = tabs.Items.Count;
            if (count == 0) return;
            double width = Math.Max(46, Math.Floor((viewport.Bounds.Width - 3 * (count - 1)) / count));
            foreach (var tab in tabs.Items.OfType<TabStripItem>()) tab.Width = width;
        }

        void Navigate(object sender, KeyEventArgs e)
        {
            int count = tabs.Items.Count;
            if (count == 0) return;
            int index = tabs.SelectedIndex;
            switch (e.Key)
            {
                case Key.Left: index = (index + count - 1) % count; break;
                case Key.Right: index = (index + 1) % count; break;
                case Key.Home: index = 0; break;
                case Key.End: index = count - 1; break;
                case Key.Enter:
                case Key.Space:
                    if (index >= 0) Chosen?.Invoke((string)((TabStripItem)tabs.Items[index]).Tag);
                    e.Handled = true;
                    return;
                default: return;
            }
            var active = (TabStripItem)tabs.Items[index];
            // Focus first so selection callbacks preserve the keyboard focus cue.
            active.Focus(NavigationMethod.Directional);
            tabs.SelectedIndex = index;
            active.BringIntoView();
            e.Handled = true;
        }

        void ScrollHorizontally(object sender, PointerWheelEventArgs e)
        {
            double max = viewport.Extent.Width - viewport.Viewport.Width;
            if (max <= 0) return;
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            viewport.Offset = new Vector(Math.Clamp(viewport.Offset.X - delta * 40, 0, max), 0);
            e.Handled = true;
        }
    }
}
