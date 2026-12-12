using System.Globalization;
using Avalonia.Threading;
using JeekMusic.Library;

namespace JeekMusic.Online;

internal sealed record FileTag(string Key, string Label, string Id3, string Vorbis, string Mp4)
{
    internal static readonly FileTag[] All =
    [
        new("title", "标题", "TIT2", "TITLE", "©nam"),
        new("artist", "艺术家", "TPE1", "ARTIST", "©ART"),
        new("album", "专辑", "TALB", "ALBUM", "©alb"),
        new("albumArtist", "专辑艺术家", "TPE2", "ALBUMARTIST", "aART"),
        new("genre", "流派", "TCON", "GENRE", "©gen"),
        new("year", "年份", "TDRC", "DATE", "©day"),
        new("trackNo", "音轨号", "TRCK", "TRACKNUMBER", "trkn"),
        new("discNo", "碟号", "TPOS", "DISCNUMBER", "disk")
    ];

    internal string Value(Track t) => (Key switch
    {
        "title" => t.TitleTag, "artist" => t.ArtistRaw?.Replace("\0", " / "),
        "album" => t.Album, "albumArtist" => t.AlbumArtist, "genre" => t.Genre,
        "year" => t.Year?.ToString(), "trackNo" => t.TrackNo?.ToString(), "discNo" => t.DiscNo?.ToString(),
        _ => throw new InvalidOperationException()
    }) ?? "";

    internal string Normalize(string input)
    {
        var value = input.Trim();
        if (value.Length == 0) return "";
        if (Key is "year" or "trackNo" or "discNo")
        {
            if (!ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ||
                n == 0 || Key == "year" && n is < 1000 or > 9999)
                throw new ArgumentException(L.T("年份须为 1000–9999，音轨号和碟号须为 1–65535。"));
            return n.ToString(CultureInfo.InvariantCulture);
        }
        if (value.Length > 4096 || value.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException(L.T("请输入单行文本，最多 4096 个字符。"));
        return value;
    }

    internal static bool Supported(Track t) => t.FolderId > 0 && !t.IsCue &&
        Path.GetExtension(t.FileName).ToLowerInvariant() is ".mp3" or ".flac" or ".ogg" or ".oga" or ".opus" or ".m4a";

    internal static async Task<Track> SaveAsync(AppServices app, Track track, Dictionary<FileTag, string> input)
    {
        if (!Supported(track) || app.Library.ById(track.Id)?.TrackKey != track.TrackKey || app.Library.PathOf(track) is not { } path)
            throw new InvalidOperationException(L.T("此歌曲无法编辑文件标签。"));
        var fields = input.ToDictionary(p => p.Key, p => p.Key.Normalize(p.Value));
        if (fields.Count == 0) throw new ArgumentException("No file tags specified");
        if (app.Player.IsFileInUse(track))
            throw new InvalidOperationException(L.T("播放器正在使用此文件，请切换歌曲后重试。"));
        await Task.Run(() =>
        {
            app.Library.Watcher.Ignore(path);
            if (!TagWriter.Write(path, null, null, null, fields))
                throw new IOException(L.T("无法写入，请检查文件格式和写入权限。"));
            var info = new FileInfo(path);
            app.Db.MarkEmbedded(track.FolderId, track.Dir, track.FileName, false, false, info.Length, info.LastWriteTimeUtc.Ticks);
        });
        var refreshed = await app.Library.RefreshSyncedFilesAsync(track.FolderId, [track.RelativePath]);
        // RebuildSnapshot posts the swap to the UI dispatcher. A high-priority MCP
        // continuation may otherwise read the previous snapshot before that post runs.
        var updated = await Dispatcher.UIThread.InvokeAsync(() => app.Library.ByKey(track.TrackKey), DispatcherPriority.Background);
        if (!refreshed || updated == null)
            throw new InvalidOperationException(L.T("标签已写入，请重新扫描曲库。"));
        return updated;
    }
}

internal static partial class TagWriteFrames
{
    // Track/disc totals and the rest of a full date are not separate editor fields.
    static string WithSuffix(string key, string value, string old)
    {
        if (value.Length == 0) return "";
        if (key is "TRCK" or "TPOS" or "TRACKNUMBER" or "DISCNUMBER" && old.IndexOf('/') is var slash and >= 0)
            return value + old[slash..];
        if (key is "TDRC" or "TYER" or "DATE" or "©day" && old.Length > 4 && old[4] == '-') return value + old[4..];
        return value;
    }

    static void UpdateComments(List<byte[]> fields, Dictionary<string, string>? changes)
    {
        if (changes is null) return;
        foreach (var (key, text) in changes)
        {
            var original = fields.FirstOrDefault(f => Key(f) == key) ?? (key == "DATE" ? fields.FirstOrDefault(f => Key(f) == "YEAR") : null);
            var origKey = original is not null ? Key(original) : key;
            var old = original is not null && key is "DATE" or "TRACKNUMBER" or "DISCNUMBER"
                ? Utf8.GetString(original.AsSpan(origKey.Length + 1)) : "";
            fields.RemoveAll(f => Key(f) == key || (key == "DATE" && Key(f) == "YEAR"));
            if (text.Length != 0) fields.Add(Utf8.GetBytes(key + "=" + WithSuffix(key, text, old)));
        }
    }
}
