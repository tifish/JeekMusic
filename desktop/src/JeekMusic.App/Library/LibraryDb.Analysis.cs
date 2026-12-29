namespace JeekMusic.Library;

/// <summary>智能标签的分析结果和物化标签（设计 §10）。</summary>
public sealed partial class LibraryDb
{
    public long LatestTagReviewId() { lock(Gate) { using var c=Command("SELECT COALESCE(MAX(id),0) FROM tag_review"); return Convert.ToInt64(c.ExecuteScalar()); } }
    public IReadOnlyList<(long Id,string TrackKey,string Record)> TagReviewsAfter(long after,int limit=100)
    {
        lock(Gate) { using var c=Command("SELECT id,track_key,record FROM tag_review WHERE id>$id ORDER BY id LIMIT $n"); c.Parameters.AddWithValue("$id",after); c.Parameters.AddWithValue("$n",limit); using var r=c.ExecuteReader(); var rows=new List<(long,string,string)>(); while(r.Read()) rows.Add((r.GetInt64(0),r.GetString(1),r.GetString(2))); return rows; }
    }
    public void SaveTagReview(string key, string record)
    {
        lock (Gate) Exec("INSERT INTO tag_review(track_key, record) VALUES($k, $r)", null, ("$k", key), ("$r", record));
    }

    public IReadOnlyList<string> TagReviews(string key, int limit = 100)
    {
        lock (Gate)
        {
            using var cmd = Command("SELECT record FROM tag_review WHERE track_key=$k ORDER BY id DESC LIMIT $n");
            cmd.Parameters.AddWithValue("$k", key); cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 100));
            using var r = cmd.ExecuteReader();
            var records = new List<string>();
            while (r.Read()) records.Add(r.GetString(0));
            return records;
        }
    }

    /// <summary>某首歌的分析结果；没有时返回 null。</summary>
    public FeaturesRow? Features(string trackKey)
    {
        lock (Gate)
        {
            using var cmd = Command("SELECT track_key, signature, analyzer_version, data, failed FROM track_features WHERE track_key = $k");
            cmd.Parameters.AddWithValue("$k", trackKey);
            using var r = cmd.ExecuteReader();
            return r.Read() ? new FeaturesRow(r.GetString(0), r.GetString(1), r.GetInt32(2), r.Str(3), r.Bool(4)) : null;
        }
    }

    internal const int FeaturesBatchSize = 500;

    internal List<FeaturesRow> FeaturesForTracks(IReadOnlyCollection<string> trackKeys)
    {
        lock (Gate)
        {
            var list = new List<FeaturesRow>();
            if (trackKeys.Count == 0) return list;
            if (trackKeys.Count <= 64)
            {
                using var cmd = Command("SELECT track_key, signature, analyzer_version, data, failed FROM track_features WHERE track_key = $k");
                var keyParam = cmd.Parameters.Add("$k", Microsoft.Data.Sqlite.SqliteType.Text);
                foreach (var key in trackKeys)
                {
                    keyParam.Value = key;
                    using var r = cmd.ExecuteReader();
                    if (r.Read()) list.Add(new FeaturesRow(r.GetString(0), r.GetString(1), r.GetInt32(2), r.Str(3), r.Bool(4)));
                }
                return list;
            }
            var unique = trackKeys as ISet<string> ?? new HashSet<string>(trackKeys, StringComparer.Ordinal);
            var batch = new string[Math.Min(FeaturesBatchSize, unique.Count)];
            var count = 0;
            void RunBatch(int length)
            {
                var sql = new System.Text.StringBuilder("SELECT track_key, signature, analyzer_version, data, failed FROM track_features WHERE track_key IN (");
                for (var i = 0; i < length; i++)
                {
                    if (i > 0) sql.Append(',');
                    sql.Append("$k").Append(i);
                }
                sql.Append(')');
                using var cmd = Command(sql.ToString());
                for (var i = 0; i < length; i++)
                    cmd.Parameters.AddWithValue("$k" + i, batch[i]);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add(new FeaturesRow(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.Str(3), reader.Bool(4)));
            }
            foreach (var key in unique)
            {
                batch[count++] = key;
                if (count == batch.Length)
                {
                    RunBatch(count);
                    count = 0;
                }
            }
            if (count > 0) RunBatch(count);
            return list;
        }
    }

    /// <summary>一次写入多首歌的分析结果。</summary>
    public void SaveFeatures(IEnumerable<FeaturesRow> rows)
    {
        lock (Gate)
        {
            using var tx = Begin();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var cmd = Command("INSERT OR REPLACE INTO track_features(track_key, signature, analyzer_version, data, failed, analyzed_at) VALUES($k, $s, $v, $d, $f, $t)", tx);
            var k = cmd.Parameters.Add("$k", Microsoft.Data.Sqlite.SqliteType.Text);
            var s = cmd.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Text);
            var v = cmd.Parameters.Add("$v", Microsoft.Data.Sqlite.SqliteType.Integer);
            var d = cmd.Parameters.Add("$d", Microsoft.Data.Sqlite.SqliteType.Text);
            var f = cmd.Parameters.Add("$f", Microsoft.Data.Sqlite.SqliteType.Integer);
            var t = cmd.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Integer);
            t.Value = now;
            foreach (var row in rows)
            {
                k.Value = row.TrackKey;
                s.Value = row.Signature;
                v.Value = row.AnalyzerVersion;
                d.Value = (object?)row.Data ?? DBNull.Value;
                f.Value = row.Failed ? 1 : 0;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>"重新分析全部"：清掉分析结果，所有歌重新排队（手动修正保留）。</summary>
    public void ClearFeatures()
    {
        lock (Gate) Exec("DELETE FROM track_features");
    }

    /// <summary>用重算的结果替换全部物化标签（手动修正优先已经在调用方处理）。</summary>
    public void ReplaceAllTags(IEnumerable<(string trackKey, string dimension, string value, string source)> tags)
    {
        InTransaction(() =>
        {
            Exec("DELETE FROM track_tag");
            using var cmd = Command("INSERT OR REPLACE INTO track_tag(track_key, dimension, value, source) VALUES($k, $d, $v, $s)");
            var k = cmd.Parameters.Add("$k", Microsoft.Data.Sqlite.SqliteType.Text);
            var d = cmd.Parameters.Add("$d", Microsoft.Data.Sqlite.SqliteType.Text);
            var v = cmd.Parameters.Add("$v", Microsoft.Data.Sqlite.SqliteType.Text);
            var s = cmd.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Text);
            foreach (var (trackKey, dimension, value, source) in tags)
            {
                k.Value = trackKey;
                d.Value = dimension;
                v.Value = value;
                s.Value = source;
                cmd.ExecuteNonQuery();
            }
        });
    }
}
