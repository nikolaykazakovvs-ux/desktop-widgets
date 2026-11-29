using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;

namespace LimitsWidget
{
    sealed class ProviderTabs : Grid
    {
        readonly ScrollViewer scroll;
        readonly List<RadioButton> tabs = new List<RadioButton>();
        readonly Button previous, next;
        static Style tabStyle;
        const double Step = 46;

        public ProviderTabs(IList<ServiceSnapshot> providers, string selected, Theme theme, Action<ServiceSnapshot> choose)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal };
            AutomationProperties.SetName(this, "Провайдеры");
            foreach (var provider in providers)
            {
                string label = provider.Title ?? provider.Id;
                var badge = CardView.Badge(provider.Id, theme);
                badge.Width = badge.Height = 26;
                var tab = new RadioButton { Content = badge, Style = TabStyle(), BorderBrush = theme.Text2,
                    Tag = provider.Id, IsChecked = provider.Id == selected, Width = Step, Height = 42, ToolTip = label };
                AutomationProperties.SetName(tab, label);
                tab.Checked += (s, e) => { tab.BringIntoView(); choose(provider); };
                tab.PreviewKeyDown += (s, e) => Navigate(tab, e);
                tabs.Add(tab);
                strip.Children.Add(tab);
            }
            // Скрытая полоса остаётся прокручиваемой. Кнопки появляются только при переполнении.
            scroll = new ScrollViewer { Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false, Focusable = false };
            scroll.PreviewMouseWheel += (s, e) =>
            {
                if (scroll.ScrollableWidth <= 0 || e.Delta == 0) return;
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - Math.Sign(e.Delta) * Step);
                e.Handled = true;
            };
            previous = CardView.IconButton("", "Прокрутить вкладки влево", theme, 25, 10);
            next = CardView.IconButton("", "Прокрутить вкладки вправо", theme, 25, 10);
            previous.Click += (s, e) => scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - Step);
            next.Click += (s, e) => scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + Step);
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(scroll, 1);
            SetColumn(next, 2);
            Children.Add(previous); Children.Add(scroll); Children.Add(next);
            SizeChanged += (s, e) => UpdateButtons();
            scroll.ScrollChanged += (s, e) => UpdateButtons();
            Loaded += (s, e) =>
            {
                UpdateButtons();
                var current = tabs.FirstOrDefault(t => t.IsChecked == true);
                if (current != null && !restored) current.BringIntoView();
            };
        }

        bool restored;
        public void Restore(ProviderTabs old)
        {
            if (old == null) return;
            restored = true;
            double offset = old.scroll.HorizontalOffset;
            bool focus = old.IsKeyboardFocusWithin;
            Loaded += (s, e) =>
            {
                scroll.ScrollToHorizontalOffset(offset);
                var selected = tabs.FirstOrDefault(t => t.IsChecked == true);
                if (focus && selected != null) { selected.Focus(); selected.BringIntoView(); }
            };
        }

        static Style TabStyle()
        {
            if (tabStyle == null) tabStyle = (Style)XamlReader.Parse(
                @"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='RadioButton'>
                    <Setter Property='Cursor' Value='Hand'/>
                    <Setter Property='FocusVisualStyle'><Setter.Value><Style TargetType='Control'>
                      <Setter Property='Template'><Setter.Value><ControlTemplate>
                        <Border Width='40' Height='40' BorderThickness='2' CornerRadius='11'
                                BorderBrush='{DynamicResource {x:Static SystemColors.HighlightBrushKey}}'/>
                      </ControlTemplate></Setter.Value></Setter>
                    </Style></Setter.Value></Setter>
                    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'>
                      <ControlTemplate.Resources>
                        <TransformGroup x:Key='Raised'><ScaleTransform ScaleX='1.10' ScaleY='1.10'/><TranslateTransform Y='-2'/></TransformGroup>
                        <TransformGroup x:Key='Pressed'><ScaleTransform ScaleX='0.97' ScaleY='0.97'/><TranslateTransform Y='1'/></TransformGroup>
                        <DropShadowEffect x:Key='RestShadow' BlurRadius='2' ShadowDepth='1' Direction='270' Opacity='0.24'/>
                        <DropShadowEffect x:Key='HoverShadow' BlurRadius='5' ShadowDepth='2.5' Direction='270' Opacity='0.40'/>
                      </ControlTemplate.Resources>
                      <Grid Background='Transparent'>
                        <Grid x:Name='icon' Width='26' Height='26' RenderTransformOrigin='0.5,0.5'>
                          <Border x:Name='selection' Margin='-3' CornerRadius='8' BorderThickness='1.5'
                                  BorderBrush='{TemplateBinding BorderBrush}' Opacity='0.78' Visibility='Hidden'/>
                          <Grid x:Name='face' Effect='{StaticResource RestShadow}'>
                            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
                            <Border CornerRadius='5' BorderThickness='1' IsHitTestVisible='False'>
                              <Border.BorderBrush><LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
                                <GradientStop Color='#7FFFFFFF' Offset='0'/><GradientStop Color='#24000000' Offset='1'/>
                              </LinearGradientBrush></Border.BorderBrush>
                              <Border.Background><LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
                                <GradientStop Color='#27FFFFFF' Offset='0'/><GradientStop Color='Transparent' Offset='0.55'/>
                                <GradientStop Color='#11000000' Offset='1'/>
                              </LinearGradientBrush></Border.Background>
                            </Border>
                          </Grid>
                        </Grid>
                      </Grid>
                      <ControlTemplate.Triggers>
                        <Trigger Property='IsChecked' Value='True'>
                          <Setter TargetName='selection' Property='Visibility' Value='Visible'/>
                        </Trigger>
                        <Trigger Property='IsMouseOver' Value='True'>
                          <Setter TargetName='icon' Property='RenderTransform' Value='{StaticResource Raised}'/>
                          <Setter TargetName='face' Property='Effect' Value='{StaticResource HoverShadow}'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                          <Setter TargetName='icon' Property='RenderTransform' Value='{StaticResource Pressed}'/>
                          <Setter TargetName='face' Property='Effect' Value='{x:Null}'/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate></Setter.Value></Setter></Style>");
            return tabStyle;
        }

        void Navigate(RadioButton tab, KeyEventArgs e)
        {
            int index = tabs.IndexOf(tab);
            switch (e.Key)
            {
                case Key.Left: index = Math.Max(0, index - 1); break;
                case Key.Right: index = Math.Min(tabs.Count - 1, index + 1); break;
                case Key.Home: index = 0; break;
                case Key.End: index = tabs.Count - 1; break;
                default: return;
            }
            e.Handled = true;
            tabs[index].Focus();
            tabs[index].IsChecked = true;
        }

        void UpdateButtons()
        {
            bool overflow = tabs.Count * Step > ActualWidth + .5;
            previous.Visibility = next.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
            previous.IsEnabled = scroll.HorizontalOffset > .5;
            next.IsEnabled = scroll.HorizontalOffset < scroll.ScrollableWidth - .5;
        }
    }
}
