using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.UI;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class SettingsWindowLayoutTests
{
    [Fact]
    public async Task AllRegisteredSectionsUseCardBlocksAndFitNarrowAndWideWidthsInBothThemes()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            try
            {
                SettingsWindow.ShowFor(h.Window, activate: false);
                var win = Assert.IsType<SettingsWindow>(SettingsWindow.OpenInstance);
                var sections = SettingsWindow.RegisteredSections();
                Assert.NotEmpty(sections);

                foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    Application.Current!.RequestedThemeVariant = variant;
                    foreach (var width in new[] { 660.0, 980.0 })
                    {
                        win.Width = width;
                        foreach (var section in sections)
                        {
                            Assert.True(win.TrySelect(section), $"Failed to select section '{section}'");
                            win.UpdateLayout();
                            Dispatcher.UIThread.RunJobs();

                            var cards = win.GetVisualDescendants()
                                .OfType<Border>()
                                .Where(b => b.Classes.Contains("settings-group") && b.IsVisible)
                                .ToList();
                            Assert.NotEmpty(cards);

                            var scroll = win.GetVisualDescendants().OfType<ScrollViewer>().First(s => Grid.GetColumn(s) == 1);
                            var viewportWidth = scroll.Bounds.Width;
                            foreach (var card in cards)
                            {
                                Assert.True(card.Bounds.Width > 200, $"Section '{section}' card too narrow at width {width}");
                                Assert.True(card.Bounds.Width <= viewportWidth + 1.0,
                                    $"Section '{section}' card overflowed viewport ({card.Bounds.Width} > {viewportWidth}) at width {width}");
                            }
                        }
                    }
                }
            }
            finally
            {
                SettingsWindow.CloseOpen();
                Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
                h.Pump();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SyncSectionOrganizesCardsAndPreservesAutomationIds()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            try
            {
                SettingsWindow.ShowFor(h.Window, activate: false);
                var win = Assert.IsType<SettingsWindow>(SettingsWindow.OpenInstance);
                var host = SettingsWindow.Page();
                var groupView = JeekMusic.Sync.GroupSyncSettings.CreateView(new SettingsWindow.SettingsContext(h.App, win, h.Window), host);
                var lanView = JeekMusic.Sync.LanSyncSettings.CreateView(new SettingsWindow.SettingsContext(h.App, win, h.Window), host);

                host.Children.Add(SettingsWindow.Card("Overview", null,
                    SettingsWindow.SubCard(lanView.ServiceStatusHeader, groupView.StatusText, lanView.ServiceProblemText, groupView.ErrorText),
                    lanView.EnabledSwitch,
                    SettingsWindow.ActionRow(groupView.SyncAllButton)));
                host.Children.Add(SettingsWindow.Card("Pairing", null, lanView.PairingSubCard, groupView.PairSubCard));
                host.Children.Add(lanView.ExternalAddressExpander);
                host.Children.Add(lanView.NetworkDiagnosticsExpander);
                host.Children.Add(lanView.FileBackupsExpander);

                win.Content = new ScrollViewer { Content = host };
                win.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var expanders = host.Children.OfType<Expander>().ToList();
                Assert.Equal(3, expanders.Count);
                Assert.All(expanders, e =>
                {
                    Assert.Contains("settings-expander", e.Classes);
                    Assert.False(e.IsExpanded);
                });

                var allControls = host.GetLogicalDescendants().OfType<Control>().ToList();
                string[] expectedIds = ["mesh-sync-status", "mesh-sync-now", "mesh-pair-invitation", "mesh-pair-submit", "LanExternalAddress"];
                foreach (var id in expectedIds)
                {
                    Assert.Contains(allControls, ctrl => AutomationProperties.GetAutomationId(ctrl) == id);
                }
            }
            finally
            {
                SettingsWindow.CloseOpen();
                h.Pump();
            }
        }, CancellationToken.None);
    }
}
