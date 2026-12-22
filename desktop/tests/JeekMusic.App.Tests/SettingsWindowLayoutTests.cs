using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.Core.Sync;
using JeekMusic.Sync;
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

    [Fact]
    public async Task LargeSyncConflictListIsVirtualizedAndSupportsBatchSpecifySync()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            var tempBase = Path.Combine(Path.GetTempPath(), "jeek-sync-ui-test-" + Guid.NewGuid().ToString("N"));
            var tempRoot = Path.Combine(tempBase, "Music");
            Directory.CreateDirectory(tempRoot);
            try
            {
                var folderId = h.App.Db.AddFolder("vol-test", tempRoot, tempRoot.TrimEnd('\\') + "\\", "Music");
                var folder = h.App.Db.Folders().Single(f => f.Id == folderId);
                h.App.Library.RebuildSnapshot();
                var localRootId = h.App.LanSync.EnsureRootIdentity(folder.Id);
                var collectionId = MeshFolderCatalog.CollectionIdForName("Music");
                var mappingId = Guid.NewGuid().ToString("N");
                var remoteRootId = Guid.NewGuid().ToString("N");
                var remoteDeviceId = Guid.NewGuid().ToString("N");
                var peerId = new string('a', 64);

                var peerStore = new LanPeerStore(Path.Combine(JeekMusic.Infrastructure.AppPaths.DataDir, "sync-peers.json"));
                peerStore.UpsertLocalFolderCatalog(remoteDeviceId, new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "Music",
                        ["collectionId"] = collectionId,
                        ["rootId"] = remoteRootId,
                        ["available"] = true,
                    },
                }, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                h.App.WindowsReplicas.Store.Put("mapping", mappingId, new JsonObject
                {
                    ["mappingId"] = mappingId,
                    ["collectionId"] = collectionId,
                    ["name"] = "Music",
                    ["rootId"] = remoteRootId,
                    ["folderId"] = folder.Id,
                    ["folderIdentity"] = folder.Identity,
                    ["localRoot"] = folder.Root,
                    ["localRootId"] = localRootId,
                    ["peerId"] = peerId,
                    ["peerName"] = "FENGMINGYUPC",
                    ["remoteDeviceId"] = remoteDeviceId,
                    ["state"] = "waiting",
                    ["paused"] = false,
                    ["lastError"] = "unconfirmed_files",
                    ["failures"] = 5,
                    ["retryAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60_000,
                });

                var conflictItems = new List<(string, string, JsonObject)>(200);
                for (var i = 0; i < 200; i++)
                {
                    var path = $"Album {i / 10:D2}/Track {i:D3} - Very Long Classical Movement Name.flac";
                    conflictItems.Add(("conflict:" + mappingId, path, new JsonObject
                    {
                        ["id"] = i.ToString("x64"),
                        ["mappingId"] = mappingId,
                        ["path"] = path,
                        ["localReplicaId"] = localRootId,
                        ["remoteReplicaId"] = remoteRootId,
                        ["localDeviceId"] = h.App.GroupSync.LocalDeviceId,
                        ["remoteDeviceId"] = "remote-dev",
                        ["localVersion"] = $"m2:{300_000_000 + i * 1000}:1511156892000000000",
                        ["remoteVersion"] = $"m2:{299_500_000 + i * 1000}:1511156892000000000",
                        ["baselineVersion"] = "",
                        ["reason"] = "same_time_different_size",
                    }));
                }
                // Pre-choose one conflict with remote so batch local must preserve it.
                conflictItems[0].Item3["choice"] = remoteRootId;
                h.App.WindowsReplicas.Store.PutBatch(conflictItems);

                SettingsWindow.ShowFor(h.Window, activate: false);
                var win = Assert.IsType<SettingsWindow>(SettingsWindow.OpenInstance);
                win.Width = 880;
                win.Height = 660;
                var host = SettingsWindow.Page();
                var collectionContent = CollectionSyncSettings.BuildContent(new SettingsWindow.SettingsContext(h.App, win, h.Window), host);
                host.Children.Add(SettingsWindow.Card(L.T("同步目录列表"), null, collectionContent));
                var outerScroll = win.GetVisualDescendants().OfType<ScrollViewer>().First(s => Grid.GetColumn(s) == 1);
                outerScroll.Content = new StackPanel
                {
                    Classes = { "settings-root" },
                    Spacing = 14,
                    MaxWidth = 820,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    Children = { SettingsWindow.Heading(L.T("同步")), host },
                };
                win.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var conflictList = win.GetVisualDescendants()
                    .OfType<ListBox>()
                    .FirstOrDefault(lb => AutomationProperties.GetAutomationId(lb) == "mesh-folder-conflicts-list-" + mappingId);
                Assert.NotNull(conflictList);
                Assert.Equal(200, conflictList.ItemCount);

                // Virtualization check: 200 items must realize only a small bounded window of visual rows.
                var realizedRows = conflictList.GetVisualDescendants()
                    .OfType<Border>()
                    .Where(b => b.Classes.Contains("settings-conflict-row"))
                    .ToList();
                Assert.InRange(realizedRows.Count, 1, 25);

                // Batch action buttons & toggle exist and fit cleanly at narrow 660px width in both themes.
                var keepLocalBtn = win.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "mesh-folder-conflicts-keep-local-" + mappingId);
                var keepRemoteBtn = win.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "mesh-folder-conflicts-keep-remote-" + mappingId);
                var toggleBtn = win.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "mesh-folder-conflicts-toggle-" + mappingId);
                Assert.NotNull(keepLocalBtn);
                Assert.NotNull(keepRemoteBtn);
                Assert.NotNull(toggleBtn);
                Assert.True(keepLocalBtn.IsEnabled);
                Assert.True(keepRemoteBtn.IsEnabled);

                // Toggle collapse/expand hides and restores the virtualized list smoothly.
                Assert.True(conflictList.IsVisible);
                toggleBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                win.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.False(conflictList.IsVisible);
                toggleBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                win.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(conflictList.IsVisible);

                foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    Application.Current!.RequestedThemeVariant = variant;
                    foreach (var width in new[] { 660.0, 980.0 })
                    {
                        win.Width = width;
                        win.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                        var scroll = win.GetVisualDescendants().OfType<ScrollViewer>().First(s => Grid.GetColumn(s) == 1);
                        var cards = win.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("settings-group") && b.IsVisible);
                        foreach (var card in cards)
                            Assert.True(card.Bounds.Width <= scroll.Bounds.Width + 1.0, $"Card overflowed at width {width} ({variant})");
                    }
                }

                // Batch specify local version: chooses 199 unresolved conflicts, skips the 1 pre-chosen remote conflict, fires Changed once.
                var changedCount = 0;
                void OnChanged() => changedCount++;
                h.App.WindowsReplicas.Changed += OnChanged;
                try
                {
                    var result = h.App.WindowsReplicas.ChooseAllConflicts(mappingId, "local");
                    Assert.Equal(199, result["chosen"]!.GetValue<int>());
                    Assert.Equal(0, result["alreadyChosen"]!.GetValue<int>());
                    Assert.Equal(1, result["skipped"]!.GetValue<int>());
                    Assert.Equal(200, result["total"]!.GetValue<int>());
                    Assert.Equal(1, changedCount);

                    // Idempotent re-run does not modify or fire Changed again.
                    var second = h.App.WindowsReplicas.ChooseAllConflicts(mappingId, "local");
                    Assert.Equal(0, second["chosen"]!.GetValue<int>());
                    Assert.Equal(199, second["alreadyChosen"]!.GetValue<int>());
                    Assert.Equal(1, second["skipped"]!.GetValue<int>());
                    Assert.Equal(1, changedCount);
                }
                finally
                {
                    h.App.WindowsReplicas.Changed -= OnChanged;
                }

                // Mapping retry backoff was cleared by batch choose.
                var mappingAfter = h.App.WindowsReplicas.Store.Read("mapping", mappingId)!;
                Assert.Equal(0, mappingAfter["failures"]!.GetValue<long>());
                Assert.Equal(0, mappingAfter["retryAt"]!.GetValue<long>());
                Assert.Equal("", mappingAfter["lastError"]!.GetValue<string>());
            }
            finally
            {
                SettingsWindow.CloseOpen();
                Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
                h.Pump();
                try { Directory.Delete(tempBase, true); } catch { }
            }
        }, CancellationToken.None);
    }
}
