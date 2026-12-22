using Avalonia.Controls;
using Avalonia.VisualTree;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.UI;

public partial class MainWindow
{
    async Task ChooseArtistCover(ArtistInfo artist)
    {
        if (_covers is not { } covers) return;
        var selection = await CoverChoiceDialog.Show(this, artist, covers);
        if (selection is null) return;
        await SaveArtistCover(artist, selection.TrackId);
    }

    internal MenuItem? ArtistCoverItem(Track track)
    {
        var artists = _app.CoverArt.ArtistsForTrack(track);
        if (artists.Count == 0) return null;
        var item = new MenuItem { Header = L.T("设为艺术家封面") };
        foreach (var artist in artists)
        {
            var target = artists.Count == 1 ? item : new MenuItem { Header = artist.DisplayName };
            target.Click += async (_, _) => await SaveArtistCover(artist, track.Id, notify: true);
            if (target != item) item.Items.Add(target);
        }
        return item;
    }

    async Task SaveArtistCover(ArtistInfo artist, long? trackId, bool notify = false)
    {
        try
        {
            await _app.CoverArt.SetArtistCoverAsync(artist.NameKey, trackId);
            if (notify) _vm.ShowToast(L.F($"已更新「{artist.DisplayName}」的封面"));
        }
        catch (Exception ex)
        {
            Log.Warn("cover", "选择艺术家封面失败", ex);
            _vm.ShowToast(L.T("所选歌曲或封面已不可用"));
        }
    }

    void RefreshArtistAvatars() => RefreshArtistAvatars(null);

    void RefreshArtistAvatars(Func<string, bool>? matches)
    {
        bool Matches(ArtistInfo? artist) => artist is not null && (matches is null || matches(artist.NameKey));
        if (Matches(_vm.HeaderArtist)) LoadCoverImage(ArtistHeaderImage, force: true);
        foreach (var image in _visibleNavImages)
            if (image.DataContext is ViewModels.NavNode { Artist: { } artist } && Matches(artist)) LoadCoverImage(image, force: true);
        foreach (var image in ArtistList.GetVisualDescendants().OfType<Image>().Where(i => i.Name == "ArtistAvatarImage"))
            if (image.DataContext is ArtistInfo artist && Matches(artist)) LoadCoverImage(image, force: true);
    }
}
