using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekMusic.Library;

namespace JeekMusic.UI;

public partial class MainWindow
{
    PlayingRowVisibility _songVisibility = null!;
    PlayingRowVisibility _rememberedVisibility = null!;
    bool _songsClosed;
    int _pendingFolderRevealGeneration = -1;
    long _pendingFolderRevealSongRequest;

    void InitPlayingVisibility()
    {
        Func<Control?> viewport = () => Table.GetVisualDescendants().OfType<DataGridRowsPresenter>().FirstOrDefault();
        Func<long, bool> contains = id => _vm.Rows.Any(r => r.Track?.Id == id);
        Func<long, Control?> rowControl = id => Table.GetVisualDescendants().OfType<DataGridRow>().FirstOrDefault(r =>
            r.DataContext is ViewModels.SongRow song && song.Track?.Id == id);
        Action<long> reveal = id => { if (_vm.Rows.FirstOrDefault(r => r.Track?.Id == id) is { } row) Table.ScrollIntoView(row, null); };
        Func<double, bool> scrollBy = delta =>
        {
            if (Table.GetVisualDescendants().OfType<DataGridRowsPresenter>().FirstOrDefault() is not { } vp) return false;
            // DataGrid's rows presenter consumes pixel scroll gestures and clamps its own offset.
            // Setting ScrollBar.Value alone does not drive DataGrid's virtualized scroll pipeline.
            var scroll = new ScrollGestureEventArgs(ScrollGestureEventArgs.GetNextFreeId(), new Vector(0, delta));
            vp.RaiseEvent(scroll);
            return scroll.Handled;
        };
        _songVisibility = new PlayingRowVisibility(Table, viewport, contains, rowControl, reveal, scrollBy,
            () => !_vm.ComputingRows, () => _vm.RowsGeneration, () => _app.Player.CurrentTrack?.Id);
        _rememberedVisibility = new PlayingRowVisibility(Table, viewport, contains, rowControl, reveal, scrollBy,
            () => !_vm.ComputingRows, () => _vm.RowsGeneration, () => _vm.RememberedTrackId);
        _app.SongVisibility = _songVisibility;
        _app.RememberedVisibility = _rememberedVisibility;
        _app.Player.PlaybackStarted += RevealPlayingRow;
        _vm.RowsInvalidated += CancelPlayingReveal;
        _vm.RowsChanged += OnSongRowsChanged;
        Closed += (_, _) =>
        {
            _songsClosed = true;
            _pendingFolderRevealGeneration = -1;
            _app.Player.PlaybackStarted -= RevealPlayingRow;
            _vm.RowsInvalidated -= CancelPlayingReveal;
            _vm.RowsChanged -= OnSongRowsChanged;
            _vm.Detach();
            _songVisibility.Dispose();
            _rememberedVisibility.Dispose();
            if (ReferenceEquals(_app.SongVisibility, _songVisibility)) _app.SongVisibility = null;
            if (ReferenceEquals(_app.RememberedVisibility, _rememberedVisibility)) _app.RememberedVisibility = null;
        };
    }

    void RevealPlayingRow(Track track)
    {
        CancelRememberedReveal("playback-started");
        _songVisibility.Request(track.Id);
    }

    void CancelPlayingReveal()
    {
        _songVisibility.Cancel("view-changed");
        _rememberedVisibility.Cancel("view-changed");
    }

    void CancelRememberedReveal(string reason)
    {
        _pendingFolderRevealGeneration = -1;
        _rememberedVisibility.Cancel(reason);
    }

    void OnSongRowsChanged()
    {
        _songVisibility.Refresh();
        _rememberedVisibility.Refresh();
        if (_pendingFolderRevealGeneration != _vm.RowsGeneration) return;
        var generation = _vm.RowsGeneration;
        var songRequest = _pendingFolderRevealSongRequest;
        _pendingFolderRevealGeneration = -1;
        if (_songsClosed || _songVisibility.RequestVersion != songRequest) return;
        if (_vm.RememberedTrackId is { } rememberedId)
        {
            _rememberedVisibility.Request(rememberedId);
            return;
        }
        PostScrollToTop(generation, songRequest, _rememberedVisibility.RequestVersion);
    }

    void PostScrollToTop(int generation, long songRequest, long rememberedRequest)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_songsClosed && _vm.RowsGeneration == generation &&
                _songVisibility.RequestVersion == songRequest &&
                _rememberedVisibility.RequestVersion == rememberedRequest &&
                Table.ItemsSource is not null)
                ScrollToTop();
        }, DispatcherPriority.Background);
    }

    void OnSongsNavigated()
    {
        if (_vm.Current is ViewModels.NavTarget.Folder)
        {
            _pendingFolderRevealGeneration = _vm.RowsGeneration;
            _pendingFolderRevealSongRequest = _songVisibility.RequestVersion;
            return;
        }
        _pendingFolderRevealGeneration = -1;
        PostScrollToTop(_vm.RowsGeneration, _songVisibility.RequestVersion, _rememberedVisibility.RequestVersion);
    }
}
