using Microsoft.Data.Sqlite;

namespace JeekMusic.Library;

/// <summary>音乐文件夹和歌曲的读写。</summary>
public sealed partial class LibraryDb
{
    public const char MultiValueSeparator = '\u0000';

    // ── 音乐文件夹 ──

    public List<LibraryFolder> Folders()
    {
        lock (Gate)
        {
            using var cmd = Command("SELECT id, volume_id, path_in_volume, last_root, display_name, available, added_at, identity FROM library_folder ORDER BY id");
            using var r = cmd.ExecuteReader();
            var list = new List<LibraryFolder>();
            while (r.Read())
                list.Add(new LibraryFolder
                {
                    Id = r.GetInt64(0), VolumeId = r.GetString(1), PathInVolume = r.GetString(2), Root = r.GetString(3),
                    DisplayName = r.GetString(4), Available = r.Bool(5), AddedAt = r.GetInt64(6), Identity = r.GetString(7),
                });
            return list;
        }
    }

    public long AddFolder(string volumeId, string pathInVolume, string root, string displayName)
    {
        lock (Gate)
        {
            Exec("INSERT INTO library_folder(volume_id, path_in_volume, last_root, display_name, available, added_at) VALUES($v, $p, $r, $n, 1, $t)",
                null, ("$v", volumeId), ("$p", pathInVolume), ("$r", root), ("$n", displayName), ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            return (long)Scalar("SELECT last_insert_rowid()")!;
        }
    }

    public void UpdateFolderLocation(long id, string root, bool available)
    {
        lock (Gate) Exec("UPDATE library_folder SET last_root = $r, available = $a WHERE id = $id", null, ("$r", root), ("$a", available ? 1 : 0), ("$id", id));
    }

    /// <summary>移除音乐文件夹：其中的歌一起删除（播放列表条目引用的是 track_key，保留，显示为不可用，需求 L-2）。</summary>
    public void RemoveFolder(long id)
    {
        lock (Gate) Exec("DELETE FROM library_folder WHERE id = $id", null, ("$id", id));
    }

    // ── 歌曲 ──

    const string TrackColumns =
        "id, track_key, folder_id, dir, file_name, title_tag, title, album, album_artist, album_key, artist_raw, artist_display, " +
        "artist_inferred, artists, track_no, disc_no, year, genre, duration_ms, codec, bitrate, sample_rate, bits_per_sample, channels, " +
        "has_lyrics, has_cover, cue_track_no, start_ms, end_ms, mtime, size, sort_title, sort_file, sort_artist";
    static readonly string TrackUpdates=string.Join(", ",TrackColumns.Split(',').Skip(1).Select(c=>$"{c.Trim()}=excluded.{c.Trim()}"));

    public List<Track> AllTracks()
    {
        lock (Gate)
        {
            using var cmd = Command($"SELECT {TrackColumns} FROM track");
            return ReadTracks(cmd);
        }
    }

    static List<Track> ReadTracks(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<Track>();
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        var artistLists = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        string Pool(string value)
        {
            if (strings.TryGetValue(value, out var present)) return present;
            strings[value] = value; return value;
        }
        string? Optional(int index) => r.Str(index) is { } value ? Pool(value) : null;
        while (r.Read())
        {
            var artists = r.GetString(13);
            if (!artistLists.TryGetValue(artists, out var names))
                artistLists[artists] = names = artists.Length == 0 ? [] : artists.Split(MultiValueSeparator).Select(Pool).ToArray();
            list.Add(new Track
            {
                Id = r.GetInt64(0), TrackKey = r.GetString(1), FolderId = r.GetInt64(2), Dir = Pool(r.GetString(3)), FileName = r.GetString(4),
                TitleTag = Optional(5), Title = Pool(r.GetString(6)), Album = Optional(7), AlbumArtist = Optional(8), AlbumKey = Optional(9),
                ArtistRaw = Optional(10), ArtistDisplay = Pool(r.GetString(11)), ArtistInferred = r.Bool(12),
                Artists = names,
                TrackNo = r.Int(14), DiscNo = r.Int(15), Year = r.Int(16), Genre = Optional(17), DurationMs = r.GetInt64(18),
                Codec = Optional(19), Bitrate = r.Int(20), SampleRate = r.Int(21), BitsPerSample = r.Int(22), Channels = r.Int(23),
                HasEmbeddedLyrics = r.Bool(24), HasEmbeddedCover = r.Bool(25),
                CueTrackNo = r.Int(26), StartMs = r.Long(27), EndMs = r.Long(28), Mtime = r.GetInt64(29), Size = r.GetInt64(30),
                SortTitle = Pool(r.GetString(31)), SortFile = r.GetString(32), SortArtist = Pool(r.GetString(33)),
            });
        }
        return list;
    }

    /// <summary>增量扫描用：一次读取某文件夹下所有已有文件的状态及现有 track_key→id 映射，避免逐文件查询 ExistingIds。</summary>
    internal (Dictionary<string, (long mtime, long size)> States, Dictionary<string, Dictionary<string, long>> IdsByFile) FileStatesWithIds(long folderId)
    {
        lock (Gate)
        {
            using var cmd = Command("SELECT id, track_key, dir, file_name, mtime, size FROM track WHERE folder_id = $f");
            cmd.Parameters.AddWithValue("$f", folderId);
            using var r = cmd.ExecuteReader();
            var states = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
            var idsByFile = new Dictionary<string, Dictionary<string, long>>(StringComparer.OrdinalIgnoreCase);
            while (r.Read())
            {
                var id = r.GetInt64(0);
                var trackKey = r.GetString(1);
                var rel = r.GetString(2) + r.GetString(3);
                states[rel] = (r.GetInt64(4), r.GetInt64(5));
                if (!idsByFile.TryGetValue(rel, out var map)) idsByFile[rel] = map = new Dictionary<string, long>();
                map[trackKey] = id;
            }
            return (states, idsByFile);
        }
    }

    /// <summary>增量扫描用：某个音乐文件夹里已有的文件（CUE 虚拟歌曲按实际文件合并）→ (修改时间, 大小)。</summary>
    public Dictionary<string, (long mtime, long size)> FileStates(long folderId)
    {
        lock (Gate)
        {
            using var cmd = Command("SELECT dir, file_name, mtime, size FROM track WHERE folder_id = $f");
            cmd.Parameters.AddWithValue("$f", folderId);
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
            while (r.Read()) map[r.GetString(0) + r.GetString(1)] = (r.GetInt64(2), r.GetInt64(3));
            return map;
        }
    }

    /// <summary>某个音乐文件夹里记录的 .cue 文件 → (修改时间, 大小)。</summary>
    public Dictionary<string, (long mtime, long size)> SideFiles(long folderId)
    {
        lock (Gate)
        {
            using var cmd = Command("SELECT rel_path, mtime, size FROM side_file WHERE folder_id = $f");
            cmd.Parameters.AddWithValue("$f", folderId);
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
            while (r.Read()) map[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
            return map;
        }
    }

    public void SetSideFile(SqliteTransaction tx, long folderId, string relPath, long mtime, long size) =>
        Exec("INSERT OR REPLACE INTO side_file(folder_id, rel_path, mtime, size) VALUES($f, $p, $m, $s)", tx, ("$f", folderId), ("$p", relPath), ("$m", mtime), ("$s", size));

    public void DeleteSideFile(SqliteTransaction tx, long folderId, string relPath) =>
        Exec("DELETE FROM side_file WHERE folder_id = $f AND rel_path = $p", tx, ("$f", folderId), ("$p", relPath));

    /// <summary>显式清空文件夹的歌曲和 .cue 记录，同时级联删除依赖数据；普通重建不得使用。</summary>
    public void ClearFolder(long folderId)
    {
        lock (Gate)
        {
            Exec("DELETE FROM track WHERE folder_id = $f", null, ("$f", folderId));
            Exec("DELETE FROM side_file WHERE folder_id = $f", null, ("$f", folderId));
        }
    }

    /// <summary>某个文件现有的歌曲 id（普通歌曲一条，CUE 整轨多条）：重新解析时沿用 id，播放队列等不受影响。</summary>
    public Dictionary<string, long> ExistingIds(SqliteTransaction tx, long folderId, string dir, string fileName)
    {
        using var cmd = Command("SELECT track_key, id FROM track WHERE folder_id = $f AND dir = $d AND file_name = $n COLLATE NOCASE", tx);
        cmd.Parameters.AddWithValue("$f", folderId);
        cmd.Parameters.AddWithValue("$d", dir);
        cmd.Parameters.AddWithValue("$n", fileName);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, long>();
        while (r.Read()) map[r.GetString(0)] = r.GetInt64(1);
        return map;
    }

    static readonly string InsertTrackSql =
        "INSERT INTO track(" + TrackColumns[4..] + ") VALUES(" +
        "$key, $folder, $dir, $file, $titleTag, $title, $album, $albumArtist, $albumKey, $artistRaw, $artistDisplay, $inferred, $artists, " +
        "$trackNo, $discNo, $year, $genre, $duration, $codec, $bitrate, $rate, $bits, $channels, $lyrics, $cover, $cueNo, $start, $end, " +
        "$mtime, $size, $sortTitle, $sortFile, $sortArtist)";
    static readonly string UpsertTrackSql =
        "INSERT INTO track(" + TrackColumns + ") VALUES($id, " +
        "$key, $folder, $dir, $file, $titleTag, $title, $album, $albumArtist, $albumKey, $artistRaw, $artistDisplay, $inferred, $artists, " +
        "$trackNo, $discNo, $year, $genre, $duration, $codec, $bitrate, $rate, $bits, $channels, $lyrics, $cover, $cueNo, $start, $end, " +
        "$mtime, $size, $sortTitle, $sortFile, $sortArtist) ON CONFLICT(id) DO UPDATE SET " + TrackUpdates;

    /// <summary>写入一个文件解析出的歌曲（替换这个文件原有的全部条目）。</summary>
    public void ReplaceFile(SqliteTransaction tx, long folderId, string dir, string fileName, IReadOnlyList<Track> tracks)
    {
        var existing = ExistingIds(tx, folderId, dir, fileName);
        using var writer = new TrackBatchWriter(this, tx);
        writer.Replace(existing, tracks);
    }

    internal TrackBatchWriter CreateTrackBatchWriter(SqliteTransaction tx) => new(this, tx);

    internal sealed class TrackBatchWriter : IDisposable
    {
        readonly LibraryDb _db;
        readonly SqliteTransaction _tx;
        SqliteCommand? _insertCmd;
        SqliteCommand? _upsertCmd;
        SqliteCommand? _deleteCmd;
        SqliteParameter? _deleteId;
        SqliteParameter[]? _insertParams;
        SqliteParameter[]? _upsertParams;

        public TrackBatchWriter(LibraryDb db, SqliteTransaction tx)
        {
            _db = db;
            _tx = tx;
        }

        public void Replace(IReadOnlyDictionary<string, long> existingIds, IReadOnlyList<Track> tracks)
        {
            if (existingIds.Count > 0)
            {
                HashSet<long>? keep = null;
                foreach (var t in tracks)
                    if (t.Id != 0) (keep ??= new HashSet<long>()).Add(t.Id);
                foreach (var (_, id) in existingIds)
                {
                    if (keep is not null && keep.Contains(id)) continue;
                    if (_deleteCmd is null)
                    {
                        _deleteCmd = _db.Command("DELETE FROM track WHERE id = $id", _tx);
                        _deleteId = _deleteCmd.Parameters.Add("$id", SqliteType.Integer);
                    }
                    _deleteId!.Value = id;
                    _deleteCmd.ExecuteNonQuery();
                }
            }
            for (var i = 0; i < tracks.Count; i++) WriteTrack(tracks[i]);
        }

        void WriteTrack(Track t)
        {
            if (t.Id == 0)
            {
                if (_insertCmd is null)
                {
                    _insertCmd = _db.Command(InsertTrackSql, _tx);
                    _insertParams = CreateCommonParameters(_insertCmd, includeId: false);
                }
                BindCommonParameters(_insertParams!, t, includeId: false);
                _insertCmd.ExecuteNonQuery();
            }
            else
            {
                if (_upsertCmd is null)
                {
                    _upsertCmd = _db.Command(UpsertTrackSql, _tx);
                    _upsertParams = CreateCommonParameters(_upsertCmd, includeId: true);
                }
                BindCommonParameters(_upsertParams!, t, includeId: true);
                _upsertCmd.ExecuteNonQuery();
            }
        }

        static readonly string[] InsertParamNames =
            ["$key", "$folder", "$dir", "$file", "$titleTag", "$title", "$album", "$albumArtist", "$albumKey", "$artistRaw", "$artistDisplay", "$inferred", "$artists", "$trackNo", "$discNo", "$year", "$genre", "$duration", "$codec", "$bitrate", "$rate", "$bits", "$channels", "$lyrics", "$cover", "$cueNo", "$start", "$end", "$mtime", "$size", "$sortTitle", "$sortFile", "$sortArtist"];
        static readonly string[] UpsertParamNames =
            ["$id", "$key", "$folder", "$dir", "$file", "$titleTag", "$title", "$album", "$albumArtist", "$albumKey", "$artistRaw", "$artistDisplay", "$inferred", "$artists", "$trackNo", "$discNo", "$year", "$genre", "$duration", "$codec", "$bitrate", "$rate", "$bits", "$channels", "$lyrics", "$cover", "$cueNo", "$start", "$end", "$mtime", "$size", "$sortTitle", "$sortFile", "$sortArtist"];

        static SqliteParameter[] CreateCommonParameters(SqliteCommand cmd, bool includeId)
        {
            var names = includeId ? UpsertParamNames : InsertParamNames;
            var parameters = new SqliteParameter[names.Length];
            for (var i = 0; i < names.Length; i++) parameters[i] = cmd.Parameters.AddWithValue(names[i], DBNull.Value);
            return parameters;
        }

        static void BindCommonParameters(SqliteParameter[] p, Track t, bool includeId)
        {
            var i = 0;
            if (includeId) p[i++].Value = t.Id;
            p[i++].Value = t.TrackKey;
            p[i++].Value = t.FolderId;
            p[i++].Value = t.Dir;
            p[i++].Value = t.FileName;
            p[i++].Value = (object?)t.TitleTag ?? DBNull.Value;
            p[i++].Value = t.Title;
            p[i++].Value = (object?)t.Album ?? DBNull.Value;
            p[i++].Value = (object?)t.AlbumArtist ?? DBNull.Value;
            p[i++].Value = (object?)t.AlbumKey ?? DBNull.Value;
            p[i++].Value = (object?)t.ArtistRaw ?? DBNull.Value;
            p[i++].Value = t.ArtistDisplay;
            p[i++].Value = t.ArtistInferred ? 1 : 0;
            p[i++].Value = t.Artists.Count == 0 ? "" : t.Artists.Count == 1 ? t.Artists[0] : string.Join(MultiValueSeparator, t.Artists);
            p[i++].Value = (object?)t.TrackNo ?? DBNull.Value;
            p[i++].Value = (object?)t.DiscNo ?? DBNull.Value;
            p[i++].Value = (object?)t.Year ?? DBNull.Value;
            p[i++].Value = (object?)t.Genre ?? DBNull.Value;
            p[i++].Value = t.DurationMs;
            p[i++].Value = (object?)t.Codec ?? DBNull.Value;
            p[i++].Value = (object?)t.Bitrate ?? DBNull.Value;
            p[i++].Value = (object?)t.SampleRate ?? DBNull.Value;
            p[i++].Value = (object?)t.BitsPerSample ?? DBNull.Value;
            p[i++].Value = (object?)t.Channels ?? DBNull.Value;
            p[i++].Value = t.HasEmbeddedLyrics ? 1 : 0;
            p[i++].Value = t.HasEmbeddedCover ? 1 : 0;
            p[i++].Value = (object?)t.CueTrackNo ?? DBNull.Value;
            p[i++].Value = (object?)t.StartMs ?? DBNull.Value;
            p[i++].Value = (object?)t.EndMs ?? DBNull.Value;
            p[i++].Value = t.Mtime;
            p[i++].Value = t.Size;
            p[i++].Value = t.SortTitle;
            p[i++].Value = t.SortFile;
            p[i++].Value = t.SortArtist;
        }

        public void Dispose()
        {
            _insertCmd?.Dispose();
            _upsertCmd?.Dispose();
            _deleteCmd?.Dispose();
        }
    }

    /// <summary>删除不再存在的文件的全部条目（包括 CUE 虚拟歌曲）。</summary>
    public void DeleteFile(SqliteTransaction tx, long folderId, string relativePath)
    {
        var slash = relativePath.LastIndexOf('\\');
        var dir = slash < 0 ? "" : relativePath[..(slash + 1)];
        var name = relativePath[(slash + 1)..];
        Exec("DELETE FROM track WHERE folder_id = $f AND dir = $d AND file_name = $n COLLATE NOCASE", tx, ("$f", folderId), ("$d", dir), ("$n", name));
    }

    /// <summary>用新规则重算的派生字段（改分隔符、例外名单、文件名推断或网址广告标签清洗后；需求 SY-4）。</summary>
    public void UpdateDerived(IEnumerable<Track> tracks)
    {
        lock (Gate)
        {
            using var tx = Begin();
            using var cmd = Command("UPDATE track SET title = $t, album = $al, album_artist = $aa, album_key = $ak, artist_display = $d, artist_inferred = $i, artists = $a, sort_title = $st, sort_artist = $sa WHERE id = $id", tx);
            var pTitle = cmd.Parameters.Add("$t", SqliteType.Text);
            var pAlbum = cmd.Parameters.Add("$al", SqliteType.Text);
            var pAlbumArtist = cmd.Parameters.Add("$aa", SqliteType.Text);
            var pAlbumKey = cmd.Parameters.Add("$ak", SqliteType.Text);
            var pDisp = cmd.Parameters.Add("$d", SqliteType.Text);
            var pInf = cmd.Parameters.Add("$i", SqliteType.Integer);
            var pArt = cmd.Parameters.Add("$a", SqliteType.Text);
            var pSt = cmd.Parameters.Add("$st", SqliteType.Text);
            var pSa = cmd.Parameters.Add("$sa", SqliteType.Text);
            var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var t in tracks)
            {
                pTitle.Value = t.Title;
                pAlbum.Value = (object?)t.Album ?? DBNull.Value;
                pAlbumArtist.Value = (object?)t.AlbumArtist ?? DBNull.Value;
                pAlbumKey.Value = (object?)t.AlbumKey ?? DBNull.Value;
                pDisp.Value = t.ArtistDisplay;
                pInf.Value = t.ArtistInferred ? 1 : 0;
                pArt.Value = t.Artists.Count == 0 ? "" : t.Artists.Count == 1 ? t.Artists[0] : string.Join(MultiValueSeparator, t.Artists);
                pSt.Value = t.SortTitle;
                pSa.Value = t.SortArtist;
                pId.Value = t.Id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>改名、移动文件后更新路径（track_key 也变了，引用它的表一起改，需求 F-10）。</summary>
    public void MoveTrackFile(SqliteTransaction tx, long oldFolderId, string oldRelativePath, long newFolderId, string newDir, string newFileName,
        Func<string, string> newKeyOf, long mtime, string newSortFile)
    {
        var slash = oldRelativePath.LastIndexOf('\\');
        var oldDir = slash < 0 ? "" : oldRelativePath[..(slash + 1)];
        var oldName = oldRelativePath[(slash + 1)..];
        using var cmd = Command("SELECT id, track_key, mtime, size, start_ms, end_ms, duration_ms FROM track WHERE folder_id = $f AND dir = $d AND file_name = $n COLLATE NOCASE", tx);
        cmd.Parameters.AddWithValue("$f", oldFolderId);
        cmd.Parameters.AddWithValue("$d", oldDir);
        cmd.Parameters.AddWithValue("$n", oldName);
        var rows = new List<(long id, string key, long oldMtime, long size, long? startMs, long? endMs, long durationMs)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
                r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt64(5), r.GetInt64(6)));
        foreach (var (id, oldKey, oldMtime, size, startMs, endMs, durationMs) in rows)
        {
            var newKey = newKeyOf(oldKey);
            var oldSig = SingingLanguage.Signature(oldMtime, size, startMs, endMs, durationMs);
            var newSig = SingingLanguage.Signature(mtime, size, startMs, endMs, durationMs);
            var languages = new List<(string sig, string data, string source, long updatedAt)>();
            using (var langCmd = Command("SELECT signature, data, source, updated_at FROM track_language WHERE track_key = $k", tx))
            {
                langCmd.Parameters.AddWithValue("$k", oldKey);
                using var lr = langCmd.ExecuteReader();
                while (lr.Read()) languages.Add((lr.GetString(0), lr.GetString(1), lr.GetString(2), lr.GetInt64(3)));
            }
            if (languages.Count > 0) Exec("DELETE FROM track_language WHERE track_key = $k", tx, ("$k", oldKey));
            Exec("UPDATE track SET folder_id = $f, dir = $d, file_name = $n, track_key = $k, mtime = $m, sort_file = $s WHERE id = $id", tx,
                ("$f", newFolderId), ("$d", newDir), ("$n", newFileName), ("$k", newKey), ("$m", mtime), ("$s", newSortFile), ("$id", id));
            RekeyReferences(tx, oldKey, newKey);
            foreach (var (sig, data, source, updatedAt) in languages)
                Exec("INSERT OR REPLACE INTO track_language(track_key, signature, data, source, updated_at) VALUES($k, $sig, $d, $s, $at)", tx,
                    ("$k", newKey), ("$sig", sig == oldSig ? newSig : sig), ("$d", data), ("$s", source), ("$at", updatedAt));
        }
    }

    /// <summary>track_key 变了：播放列表、手动修正、分析结果、歌词偏移、队列跟着改。</summary>
    public void RekeyReferences(SqliteTransaction tx, string oldKey, string newKey)
    {
        Exec("UPDATE kv SET value = $new WHERE key GLOB 'folder-cover:*' AND value = $old", tx, ("$new", newKey), ("$old", oldKey));
        foreach (var table in new[] { "playlist_item", "tag_override", "tag_review", "track_tag", "track_features", "lyrics_offset", "lyrics_cache", "queue_item", "folder_playback" })
            Exec($"UPDATE OR REPLACE {table} SET track_key = $new WHERE track_key = $old", tx, ("$new", newKey), ("$old", oldKey));
    }
}
