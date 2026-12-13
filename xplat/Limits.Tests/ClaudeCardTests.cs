using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.LogicalTree;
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
                    WrapPanel Parts(string prefix) => Assert.Single(window.GetLogicalDescendants().OfType<WrapPanel>(),
                        p => p.GetLogicalDescendants().OfType<TextBlock>().Any(x => x.Text.StartsWith(prefix, StringComparison.Ordinal)));

                    var week = Toggle("week-products");
                    Assert.Equal("⌄", week.Content);
                    Assert.False(Parts("Чаты").IsVisible);
                    Assert.False(Parts("Сообщения").IsVisible);
                    week.IsChecked = true;
                    Assert.True(Parts("Чаты").IsVisible);
                    Assert.False(Parts("Сообщения").IsVisible);

                    window.ApplyAppearance(true); // rebuilds card rows through the same RefreshCards as the timer
                    Assert.NotSame(week, Toggle("week-products"));
                    Assert.True(Toggle("week-products").IsChecked);
                    Assert.True(Parts("Чаты").IsVisible);
                    Assert.False(Toggle("duet").IsChecked);
                    Toggle("duet").IsChecked = true;
                    Toggle("week-products").IsChecked = false;
                    window.ApplyAppearance(false);
                    Assert.False(Parts("Чаты").IsVisible);
                    Assert.True(Parts("Сообщения").IsVisible);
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

    public static class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
