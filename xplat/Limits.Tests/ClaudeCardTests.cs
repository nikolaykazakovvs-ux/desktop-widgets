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
using Avalonia.Input;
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
using ChevronPath = Avalonia.Controls.Shapes.Path;
using Rect = Avalonia.Rect;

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
                    var duet = Toggle("duet");
                    string Label(string key) => Assert.Single(snapshot.Bars, bar => bar.DetailsKey == key).Label;
                    void AssertDisclosure(ToggleButton button, string key, bool expanded)
                    {
                        Assert.Equal(expanded, button.IsChecked);
                        Assert.Null(button.Content);
                        Assert.Contains("details-toggle", button.Classes);
                        Assert.Equal(StandardCursorType.Hand.ToString(), button.Cursor?.ToString());
                        Assert.Equal("Limits.Details.claude." + key, AutomationProperties.GetAutomationId(button));
                        Assert.Equal((expanded ? "Свернуть: " : "Показать разбивку: ") + Label(key),
                            AutomationProperties.GetName(button));
                        Assert.Equal(expanded ? "Свернуть разбивку" : "Показать разбивку", ToolTip.GetTip(button));
                    }

                    AssertDisclosure(week, "week-products", false);
                    AssertDisclosure(duet, "duet", false);
                    Assert.False(Tree("week-products").IsVisible);
                    Assert.False(Tree("duet").IsVisible);
                    week.IsChecked = true;
                    AssertDisclosure(week, "week-products", true);
                    AssertDisclosure(duet, "duet", false);
                    Assert.True(Tree("week-products").IsVisible);
                    Assert.False(Tree("duet").IsVisible);
                    AssertVerticalTree(Tree("week-products"), "Чаты", Fmt.Percent(50));
                    AssertVerticalTree(Tree("duet"), "Сообщения", Fmt.Percent(30));

                    window.ApplyAppearance(true); // rebuilds card rows through the same RefreshCards as the timer
                    Assert.NotSame(week, Toggle("week-products"));
                    AssertDisclosure(Toggle("week-products"), "week-products", true);
                    Assert.True(Tree("week-products").IsVisible);
                    AssertDisclosure(Toggle("duet"), "duet", false);
                    Toggle("duet").IsChecked = true;
                    Toggle("week-products").IsChecked = false;
                    window.ApplyAppearance(false);
                    AssertDisclosure(Toggle("week-products"), "week-products", false);
                    AssertDisclosure(Toggle("duet"), "duet", true);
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
    public async Task WeekTreeGivesClaudeDuetItsOwnMarkerColor()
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
                    window.ApplyAppearance(false);
                    var snapshot = new ServiceSnapshot { Id = config.Id, Status = SvcStatus.Ok };
                    // Duet at an even position: a color picked by position would repeat the Cowork color.
                    Assert.True(ClaudeParser.FillFromUsage(snapshot, Json.Parse("""
                        {"rate_limits":{"five_hour":null,"seven_day":{"utilization":13},
                        "seven_day_breakdown":{"rows":[
                          {"key":"cowork","percent":10,"percent_of_limit":4},{"key":"claude_code","percent":52,"percent_of_limit":4},
                          {"key":"claude_duet","percent":38,"percent_of_limit":5}]}}}
                        """), DateTime.Now));
                    window.Render(snapshot);

                    var tree = Assert.Single(window.GetLogicalDescendants().OfType<Border>(),
                        b => AutomationProperties.GetAutomationId(b) == "Limits.DetailsTree.claude.week-products");
                    var heads = Assert.IsType<StackPanel>(tree.Child).Children.OfType<StackPanel>()
                        .Select(row => Assert.IsType<Grid>(row.Children[0])).ToArray();
                    Assert.Equal(new[] { "Cowork", "Claude Code", "Claude Duet" },
                        heads.Select(head => head.Children.OfType<TextBlock>().First().Text));
                    Color Marker(Grid head) => Assert.IsAssignableFrom<ISolidColorBrush>(
                        Assert.Single(head.Children.OfType<Avalonia.Controls.Shapes.Ellipse>()).Fill).Color;
                    Assert.Equal(Color.Parse("#AA6D00"), Marker(heads[2])); // the card's warning tone
                    Assert.NotEqual(Marker(heads[0]), Marker(heads[2]));
                    Assert.NotEqual(Marker(heads[1]), Marker(heads[2]));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaintsCenteredDisclosureButtonWithCardPaletteUnderFluentTheme(bool dark)
    {
        var root = Directory.CreateTempSubdirectory("limits-headless-");
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(HeadlessFluentApp));
            await session.Dispatch(() =>
            {
                Application.Current.RequestedThemeVariant = dark ? ThemeVariant.Light : ThemeVariant.Dark;
                var state = new StateStore(root.FullName) { Compact = true };
                var config = ServiceConfig.ClaudeDefaults();
                var window = new CardWindow(state, [config]);
                try
                {
                    window.ApplyAppearance(dark);
                    var snapshot = new ServiceSnapshot { Id = config.Id, Status = SvcStatus.Ok };
                    Assert.True(ClaudeParser.FillFromUsage(snapshot, Json.Parse("""
                        {"rate_limits":{"five_hour":null,"seven_day":{"utilization":40},
                        "seven_day_breakdown":{"rows":[{"key":"chat","percent":20}]}}}
                        """), DateTime.Now));
                    window.Render(snapshot);
                    // Measure just the disclosure; the card's unrelated icons share Geometry across headless sessions.
                    var button = Assert.Single(window.GetLogicalDescendants().OfType<ToggleButton>(),
                        b => AutomationProperties.GetAutomationId(b) == "Limits.Details.claude.week-products");
                    button.ApplyTemplate();
                    var visuals = button.GetVisualDescendants().ToArray();
                    var face = Assert.Single(visuals.OfType<Border>(), b => b.Name == "Face");
                    var glyph = Assert.IsType<Panel>(face.Child);
                    Assert.Equal("Glyph", glyph.Name);
                    var down = Assert.Single(glyph.Children.OfType<ChevronPath>(), p => p.Name == "ChevronDown");
                    var up = Assert.Single(glyph.Children.OfType<ChevronPath>(), p => p.Name == "ChevronUp");
                    Assert.Empty(visuals.OfType<ContentPresenter>());
                    Assert.True(Application.Current.TryGetResource("SystemAccentColor", window.ActualThemeVariant, out var accentValue));
                    var accent = Assert.IsType<Color>(accentValue);

                    void AssertColor(IBrush brush, string light, string darkColor)
                    {
                        var color = Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
                        Assert.Equal(Color.Parse(dark ? darkColor : light), color);
                        Assert.NotEqual(accent, color);
                    }

                    void AssertFace(string light, string darkColor, bool activeBorder, BoxShadows shadow)
                    {
                        AssertColor(face.Background, light, darkColor);
                        AssertColor(face.BorderBrush, activeBorder ? "#38000000" : "#26000000",
                            activeBorder ? "#47FFFFFF" : "#2EFFFFFF");
                        Assert.Equal(shadow, face.BoxShadow);
                    }

                    void Set(string pseudo, bool on) => ((IPseudoClasses)button.Classes).Set(pseudo, on);
                    void AssertLayout()
                    {
                        button.Measure(new Size(40, 24));
                        button.Arrange(new Rect(0, 0, 22, 18));
                        Assert.Equal(new Size(22, 18), face.Bounds.Size);
                        Assert.Equal(new Size(12, 8), glyph.Bounds.Size);
                        Assert.Equal(new Rect(face.Bounds.Size).Center, glyph.TranslatePoint(new Rect(glyph.Bounds.Size).Center, face));
                    }

                    Assert.Equal(new Thickness(1), face.BorderThickness);
                    Assert.Equal(new CornerRadius(5), face.CornerRadius);
                    Assert.Null(button.FocusAdorner);
                    foreach (var path in new[] { down, up })
                    {
                        Assert.NotNull(path.Data);
                        Assert.Equal(1.6, path.StrokeThickness);
                        Assert.Equal(PenLineCap.Round, path.StrokeLineCap);
                        Assert.Equal(PenLineJoin.Round, path.StrokeJoin);
                        AssertColor(path.Stroke, "#3E434B", "#C4C8CF");
                    }
                    Assert.True(down.IsVisible);
                    Assert.False(up.IsVisible);
                    AssertLayout();

                    var raised = BoxShadows.Parse(dark ? "0 1 2 0 #59000000" : "0 1 2 0 #1A000000");
                    var inset = BoxShadows.Parse(dark ? "inset 0 1 2 0 #40000000" : "inset 0 1 2 0 #16000000");
                    var idle = Assert.IsType<LinearGradientBrush>(face.Background);
                    Assert.Equal(RelativePoint.TopLeft, idle.StartPoint);
                    Assert.Equal(new RelativePoint(0, 1, RelativeUnit.Relative), idle.EndPoint);
                    Assert.Equal(dark ? [Color.Parse("#30333B"), Color.Parse("#22252B")]
                        : [Color.Parse("#FFFFFF"), Color.Parse("#ECEEF1")], idle.GradientStops.Select(s => s.Color).ToArray());
                    Assert.DoesNotContain(idle.GradientStops, stop => stop.Color == accent);
                    AssertColor(face.BorderBrush, "#26000000", "#2EFFFFFF");
                    Assert.Equal(raised, face.BoxShadow);
                    Set(":focus-visible", true);
                    AssertColor(face.BorderBrush, "#8A000000", "#8AFFFFFF");
                    Assert.Same(idle, face.Background);
                    Assert.Equal(raised, face.BoxShadow);
                    Set(":focus-visible", false);

                    Set(":pointerover", true);
                    AssertFace("#E7E9ED", "#373B44", false, raised);
                    Set(":pressed", true);
                    AssertFace("#D9DCE2", "#454A54", true, inset);
                    Set(":pressed", false);
                    Set(":pointerover", false);

                    button.IsChecked = true;
                    Assert.False(down.IsVisible);
                    Assert.True(up.IsVisible);
                    AssertLayout();
                    AssertFace("#E3E6EB", "#32363F", true, inset);
                    Set(":pointerover", true);
                    AssertFace("#DEE2E8", "#3C414B", true, raised);
                    Set(":pressed", true);
                    AssertFace("#D4D8DF", "#494F5A", true, inset);
                    Set(":focus-visible", true);
                    AssertColor(face.BorderBrush, "#8A000000", "#8AFFFFFF");
                    AssertColor(face.Background, "#D4D8DF", "#494F5A");
                    Assert.Equal(inset, face.BoxShadow);
                    Set(":focus-visible", false);
                    Set(":pressed", false);
                    Set(":pointerover", false);
                    button.IsChecked = false;
                    Assert.True(down.IsVisible);
                    Assert.False(up.IsVisible);
                    Assert.Same(idle, face.Background);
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
