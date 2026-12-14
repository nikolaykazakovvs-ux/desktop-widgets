using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Claude;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

[Collection("Avalonia UI")]
public class ClaudeCardTests
{
    [Fact]
    public async Task KeepsWeekAndDuetDisclosuresIndependentAcrossCardRefresh()
    {
        var root = Directory.CreateTempSubdirectory("limits-headless-");
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
            await session.Dispatch(() =>
            {
                var state = new StateStore(root.FullName) { Compact = true };
                var config = ServiceConfig.ClaudeDefaults();
                var window = new CardWindow(state, [config]);
                try
                {
                    var snapshot = new ServiceSnapshot { Id = config.Id, Status = SvcStatus.Ok };
                    Assert.True(ClaudeParser.FillFromUsage(snapshot, Json.Parse("""
                        {"rate_limits":{"five_hour":null,"seven_day":{"utilization":100},
                        "seven_day_breakdown":{"rows":[{"key":"chat","percent":50}]},
                        "maple_sundial":{"state":"available","limit_dollars":500,"used_dollars":150,
                           "breakdown":{"rows":[{"key":"messages","percent":30}]}}}}
                        """), DateTime.Now));
                    window.Render(snapshot);

                    ToggleButton Toggle(string key) => Assert.Single(window.GetLogicalDescendants().OfType<ToggleButton>(),
                        b => AutomationProperties.GetAutomationId(b) == "Limits.Details.claude." + key);
                    Border Tree(string key) => Assert.Single(window.GetLogicalDescendants().OfType<Border>(),
                        b => AutomationProperties.GetAutomationId(b) == "Limits.DetailsTree.claude." + key);

                    var week = Toggle("week-products");
                    Assert.Equal("⌄", week.Content);
                    Assert.Contains("details-toggle", week.Classes); // calm card palette instead of the FluentTheme accent
                    Assert.NotEmpty(week.Styles);
                    Assert.False(Tree("week-products").IsVisible);
                    Assert.False(Tree("duet").IsVisible);
                    week.IsChecked = true;
                    Assert.Equal("⌃", week.Content);
                    Assert.True(Tree("week-products").IsVisible);
                    Assert.False(Tree("duet").IsVisible);
                    AssertVerticalTree(Tree("week-products"), "Чаты", Fmt.Percent(50));
                    AssertVerticalTree(Tree("duet"), "Сообщения", Fmt.Percent(30));

                    window.ApplyAppearance(true); // rebuilds card rows through the same RefreshCards as the timer
                    Assert.NotSame(week, Toggle("week-products"));
                    Assert.True(Toggle("week-products").IsChecked);
                    Assert.True(Tree("week-products").IsVisible);
                    Assert.False(Toggle("duet").IsChecked);
                    Toggle("duet").IsChecked = true;
                    Toggle("week-products").IsChecked = false;
                    window.ApplyAppearance(false);
                    Assert.False(Tree("week-products").IsVisible);
                    Assert.True(Tree("duet").IsVisible);
                    Assert.Contains(window.GetLogicalDescendants().OfType<TextBlock>(),
                        t => t.Text == "5-часовое окно закрыто до сброса недели");
                }
                finally { window.Close(); }
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            // Dispatch can complete on the Avalonia thread. Dispose joins that thread.
            if (session != null) await Task.Run(session.Dispose, CancellationToken.None);
            root.Delete(recursive: true);
        }
    }

    // A plain :pointerover style also matches a checked button, so colors alone cannot reveal a broken combined selector.
    static void AssertCombinedStateStyleMatches(ToggleButton chevron, ContentPresenter presenter, string combined)
    {
        var styles = chevron.Styles.OfType<Style>()
            .Where(s => s.Selector?.ToString()?.Contains(combined, StringComparison.Ordinal) == true).ToArray();
        Assert.NotEmpty(styles);
        // Selector.Match is internal in Avalonia, so it is called through reflection with its optional arguments.
        var match = typeof(Selector).GetMethod("Match", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(match);
        foreach (var style in styles)
        {
            object result = match.Invoke(style.Selector, [presenter, style, false]);
            var isMatch = result.GetType().GetProperty("IsMatch").GetValue(result);
            Assert.True((bool)isMatch, combined + " selector must match the live presenter");
        }
    }

    static void AssertVerticalTree(Border tree, string name, string percent)
    {
        Assert.Equal(new Thickness(1.5, 0, 0, 0), tree.BorderThickness); // guide line
        Assert.NotNull(tree.BorderBrush);
        var list = Assert.IsType<StackPanel>(tree.Child);
        Assert.Equal(Orientation.Vertical, list.Orientation);
        Assert.Empty(tree.GetLogicalDescendants().OfType<WrapPanel>());
        var row = Assert.Single(list.Children.OfType<StackPanel>(),
            r => r.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == name));
        var texts = row.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Assert.Equal(new[] { name, percent }, texts); // name on the left, percent on the right
        Assert.Contains(row.GetLogicalDescendants().OfType<Grid>(), g => g.Height == 3); // micro bar under the row
    }

    [Fact]
    public async Task FillsPartMicroBarsStrictlyProportionallyOnFractionalShares()
    {
        var root = Directory.CreateTempSubdirectory("limits-headless-");
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(HeadlessFluentApp));
            await session.Dispatch(() =>
            {
                var state = new StateStore(root.FullName) { Compact = true };
                var config = ServiceConfig.ClaudeDefaults();
                var window = new CardWindow(state, [config]);
                try
                {
                    var snapshot = new ServiceSnapshot { Id = config.Id, Status = SvcStatus.Ok };
                    Assert.True(ClaudeParser.FillFromUsage(snapshot, Json.Parse("""
                        {"rate_limits":{"five_hour":null,"seven_day":{"utilization":40},
                        "seven_day_breakdown":{"rows":[
                          {"key":"chat","percent":0.2},{"key":"claude_code","percent":0.8},
                          {"key":"cowork","percent":1.5},{"key":"other","percent":37.5}]}}}
                        """), DateTime.Now));
                    window.Render(snapshot);

                    var tree = Assert.Single(window.GetLogicalDescendants().OfType<Border>(),
                        b => AutomationProperties.GetAutomationId(b) == "Limits.DetailsTree.claude.week-products");
                    var rows = Assert.IsType<StackPanel>(tree.Child).Children.OfType<StackPanel>().ToArray();
                    Assert.Equal(4, rows.Length);
                    var expected = new[] { 0.2, 0.8, 1.5, 37.5 };
                    for (int i = 0; i < rows.Length; i++)
                    {
                        var micro = Assert.Single(rows[i].Children.OfType<Grid>(), g => g.Height == 3);
                        var fill = Assert.Single(micro.Children.OfType<Grid>());
                        Assert.Equal(2, fill.ColumnDefinitions.Count); // filled share + remainder of the scale
                        Assert.Equal(GridUnitType.Star, fill.ColumnDefinitions[0].Width.GridUnitType);
                        Assert.Equal(expected[i], fill.ColumnDefinitions[0].Width.Value, 6); // no 1.5 % minimum width
                        Assert.Equal(100 - expected[i], fill.ColumnDefinitions[1].Width.Value, 6);
                    }

                    // Star weights alone do not prove the pixels: layout rounding snaps the fill to whole pixels.
                    // The tree is laid out on its own (no window.Show(), see the note in the chevron test) at several widths.
                    var tracks = new List<double>();
                    bool anyFractionalTrack = false;
                    foreach (double treeWidth in new[] { 192.0, 302.0, 417.3 })
                    {
                        tree.IsVisible = true;
                        tree.Measure(new Size(treeWidth, double.PositiveInfinity));
                        tree.Arrange(new Avalonia.Rect(0, 0, treeWidth, tree.DesiredSize.Height)); // arrange at the full measured width, not at DesiredSize
                        for (int i = 0; i < rows.Length; i++)
                        {
                            var micro = rows[i].Children.OfType<Grid>().Single(g => g.Height == 3);
                            var fillBar = micro.Children.OfType<Grid>().Single().Children.OfType<Border>().Single();
                            double track = micro.Bounds.Width;
                            Assert.True(track > 100, $"track at {treeWidth}px is {track}");
                            if (i == 0) tracks.Add(track);
                            if (Math.Abs(track - Math.Round(track)) > 0.01) anyFractionalTrack = true;
                            double width = fillBar.Bounds.Width;
                            Assert.True(width > 0, $"{expected[i]} % fill collapsed to {width}px at {treeWidth}px");
                            Assert.Equal(track * expected[i] / 100, width, 6); // exact sub-pixel width, not snapped to whole pixels
                            Assert.Equal(expected[i] / 100, width / track, 9);
                        }
                    }

                    // Three different widths must give three different real tracks (not the same 185 px clamp).
                    Assert.Equal(3, tracks.Distinct().Count());

                    if (!anyFractionalTrack)
                    {
                        // The outer Border snaps to whole pixels under layout rounding: lay the micro bar itself out at 417.3 x 3.
                        for (int i = 0; i < rows.Length; i++)
                        {
                            var micro = rows[i].Children.OfType<Grid>().Single(g => g.Height == 3);
                            var fillBar = micro.Children.OfType<Grid>().Single().Children.OfType<Border>().Single();
                            micro.Measure(new Size(417.3, 3));
                            micro.Arrange(new Avalonia.Rect(0, 0, 417.3, 3));
                            double track = micro.Bounds.Width;
                            Assert.Equal(417.3, track, 6);
                            Assert.True(Math.Abs(track - Math.Round(track)) > 0.01, $"track {track} is not fractional");
                            double width = fillBar.Bounds.Width;
                            Assert.True(width > 0, $"{expected[i]} % fill collapsed to {width}px at 417.3px");
                            Assert.Equal(track * expected[i] / 100, width, 6);
                            Assert.Equal(expected[i] / 100, width / track, 9);
                        }
                    }
                }
                finally { window.Close(); }
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            if (session != null) await Task.Run(session.Dispose, CancellationToken.None);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PaintsDisclosureChevronPresenterWithCalmPaletteUnderFluentTheme()
    {
        var root = Directory.CreateTempSubdirectory("limits-headless-");
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(HeadlessFluentApp));
            await session.Dispatch(() =>
            {
                var state = new StateStore(root.FullName) { Compact = true };
                var config = ServiceConfig.ClaudeDefaults();
                var window = new CardWindow(state, [config]);
                try
                {
                    var snapshot = new ServiceSnapshot { Id = config.Id, Status = SvcStatus.Ok };
                    Assert.True(ClaudeParser.FillFromUsage(snapshot, Json.Parse("""
                        {"rate_limits":{"five_hour":null,"seven_day":{"utilization":40},
                        "seven_day_breakdown":{"rows":[{"key":"chat","percent":20}]}}}
                        """), DateTime.Now));
                    window.Render(snapshot);
                    // No window.Show(): layout would touch static Geometry instances owned by another headless session thread.
                    // Applying the chevron template alone is enough to build PART_ContentPresenter and match theme and card styles.

                    var chevron = Assert.Single(window.GetLogicalDescendants().OfType<ToggleButton>(),
                        b => AutomationProperties.GetAutomationId(b) == "Limits.Details.claude.week-products");
                    chevron.ApplyTemplate();
                    var presenter = Assert.Single(chevron.GetVisualDescendants().OfType<ContentPresenter>(),
                        p => p.Name == "PART_ContentPresenter");
                    Assert.True(Application.Current.TryGetResource("SystemAccentColor", window.ActualThemeVariant, out var accentValue));
                    var accent = Assert.IsType<Color>(accentValue);

                    Color Background()
                    {
                        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background);
                        return brush.Color;
                    }
                    void Set(string pseudo, bool on) => ((IPseudoClasses)chevron.Classes).Set(pseudo, on);

                    var idle = Background();
                    Assert.Equal(0, idle.A); // flat chevron, no fill
                    Set(":pointerover", true);
                    var hover = Background();
                    Assert.NotEqual(0, hover.A);
                    Assert.NotEqual(accent, hover);
                    Set(":pointerover", false);
                    Set(":pressed", true);
                    var pressed = Background();
                    Assert.NotEqual(0, pressed.A);
                    Assert.NotEqual(accent, pressed);
                    Set(":pressed", false);

                    chevron.IsChecked = true;
                    Assert.Equal(0, Background().A); // checked is not accent-filled
                    Set(":pointerover", true);
                    Assert.Equal(hover, Background());
                    AssertCombinedStateStyleMatches(chevron, presenter, ":checked:pointerover"); // chained pseudo-classes, not one ":checked:pointerover" class
                    Set(":pointerover", false);
                    Set(":pressed", true);
                    Assert.Equal(pressed, Background());
                    AssertCombinedStateStyleMatches(chevron, presenter, ":checked:pressed");
                    Set(":pressed", false);
                    Assert.Equal(0, Background().A);
                    Assert.NotEqual(accent, Background());
                }
                finally { window.Close(); }
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            if (session != null) await Task.Run(session.Dispose, CancellationToken.None);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ShowsSeparateModelLimitOnCardButKeepsItOutOfQuotasSnapshot()
    {
        var root = Directory.CreateTempSubdirectory("limits-headless-");
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
            await session.Dispatch(() =>
            {
                var state = new StateStore(root.FullName) { Compact = true };
                var config = ServiceConfig.ClaudeDefaults();
                var window = new CardWindow(state, [config]);
                try
                {
                    var snapshot = new ServiceSnapshot { Id = config.Id, Status = SvcStatus.Ok, LastAttemptAt = DateTime.UtcNow };
                    Assert.True(ClaudeParser.FillFromUsage(snapshot, Json.Parse("""
                        {"rate_limits":{"five_hour":null,"seven_day":{"utilization":40},
                        "model_scoped":[{"display_name":"Fable","utilization":25}]}}
                        """), DateTime.Now));
                    var fable = Assert.Single(snapshot.Bars, b => b.Label == "Неделя · Fable");
                    Assert.True(fable.Informational);
                    Assert.Null(fable.Quota?.PoolId);

                    window.Render(snapshot);
                    Assert.Contains(window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "Неделя · Fable");

                    var provider = QuotasProjection.ProjectProvider(snapshot);
                    string wire = QuotasProjection.Serialize([Json.Serialize(provider, false)], 300000, "live", DateTime.UtcNow);
                    Assert.DoesNotContain("Fable", wire);
                    var pools = ((System.Collections.Generic.List<object>)provider["pools"]).Cast<System.Collections.Generic.Dictionary<string, object>>();
                    Assert.Equal(["subscription.general"], pools.Select(pool => (string)pool["pool_id"]).ToArray());
                }
                finally { window.Close(); }
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            if (session != null) await Task.Run(session.Dispose, CancellationToken.None);
            root.Delete(recursive: true);
        }
    }

    public static class HeadlessFluentApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
            .AfterSetup(_ => Application.Current.Styles.Add(new FluentTheme()))
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }

    public static class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
