using System.Text.Json.Nodes;
using JeekMusic.Core.Analysis;
using JeekMusic.Infrastructure;
using JeekMusic.Library;

namespace JeekMusic.Analysis;

/// <summary>UI、MCP 和后台分析共用的智能标签结果与手动覆盖；不读取或修改音频文件。</summary>
public sealed class SmartTagService(LibraryService library)
{
    readonly Lock _recompute = new();
    public Func<string>? LearningGeneration { get; set; }
    public Func<string>? LearningDevice { get; set; }
    public Func<Track,JsonObject>? PersonalResults { get; set; }
    LibraryDb Db => library.Db;
    public event Action? ResultsChanged;

    /// <summary>读取已提交的结果，避免编辑器刚保存后读到尚未刷新的曲库快照。</summary>
    public IReadOnlyDictionary<string, SongTags> Read()
    {
        return Db.AllTags().ToDictionary(kv => kv.Key, kv => new SongTags(
            kv.Value.GetValueOrDefault("MOOD").value, kv.Value.GetValueOrDefault("VOICE").value,
            kv.Value.GetValueOrDefault("GENRE").value, kv.Value.GetValueOrDefault("MOOD").source == "MANUAL",
            kv.Value.GetValueOrDefault("VOICE").source == "MANUAL", kv.Value.GetValueOrDefault("GENRE").source == "MANUAL",
            kv.Value.GetValueOrDefault("CALMNESS").value, kv.Value.GetValueOrDefault("CALMNESS").source == "MANUAL") { Origins=kv.Value.ToDictionary(d=>d.Key,d=>d.Value.source) });
    }

    /// <summary>Read-only committed analysis explanation, shared by MCP and review snapshots.</summary>
    public JsonObject Explain(Track track)
    {
        var row = Db.Features(track.TrackKey);
        var data = FeaturesData.Parse(row?.Data);
        var evidence = AnalysisEvidence.Parse(data?.AnalysisEvidence);
        const Sensitivity sensitivity = Sensitivity.NORMAL;
        var title = ClassicalTitles.Matches(track.Title, track.Album);
        var current = row is not null && row.Signature == AnalysisFeature.Signature(track);
        var features = current ? FeaturesData.FromRow(row!) : null;
        var usable = features is not null;
        var automatic = features is not null ? TagClassifier.Classify(features, sensitivity, title).ToDictionary()
            : new Dictionary<TagDimension, Tag?>();
        if (title) automatic[TagDimension.GENRE] = Tag.CLASSICAL;
        var publicAutomatic=new JsonObject(automatic.Select(kv=>new KeyValuePair<string,JsonNode?>(kv.Key.ToString(),JsonValue.Create(kv.Value?.ToString()))));
        var personal=PersonalResults?.Invoke(track)??new JsonObject();
        foreach(var (d,result) in personal) if(Enum.TryParse<TagDimension>(d,out var dimension) && !(title && dimension==TagDimension.GENRE) && Tags.Of(dimension,result?["value"]?.GetValue<string>()) is { } value) automatic[dimension]=value;
        var overrides = Db.TagOverrides().Where(o => o.TrackKey == track.TrackKey).ToDictionary(o => o.Dimension);
        var final = new JsonObject();
        var auto = new JsonObject();
        var sources = new JsonObject();
        foreach (var d in Enum.GetValues<TagDimension>())
        {
            var name = d.ToString();
            auto[name] = automatic.GetValueOrDefault(d)?.ToString();
            var manual = Tags.Of(d, overrides.GetValueOrDefault(name)?.Value)?.ToString();
            final[name] = manual ?? automatic.GetValueOrDefault(d)?.ToString();
            sources[name] = manual is not null ? "MANUAL" : personal[name] is not null && !(title && d==TagDimension.GENRE) ? "PERSONAL" : automatic.GetValueOrDefault(d) is not null ? "AUTO" : null;
        }
        var a = usable ? evidence?.Aggregate() : null;
        const double voiceThreshold = Clap2Model.VocalThreshold;
        const double moodThreshold = Clap2Model.SportThreshold;
        const double genreThreshold = Clap2Model.ClassicalThreshold;
        return new JsonObject {
            ["trackId"] = track.Id, ["automatic"] = auto, ["publicAutomatic"]=publicAutomatic,["personal"]=personal,["final"] = final, ["sources"] = sources,
            ["classicalTitleMatched"] = title, ["genreEvidenceSource"] = title ? "ClassicalTitles (forced before manual override)" : "model",
            ["model"] = row?.AnalyzerVersion == AnalysisFeature.AnalyzerVersion ? Clap2Model.ModelFileName : null,
            ["analyzerVersion"] = row?.AnalyzerVersion, ["currentAnalyzerVersion"] = AnalysisFeature.AnalyzerVersion,
            ["rulesVersion"] = AnalysisVersions.RulesVersion, ["workoutPolicy"]="fixed_normal", ["sensitivity"]="NORMAL", ["signatureMatches"] = current, ["usable"] = usable,
            ["complete"] = usable,
            ["pendingReanalysis"] = FeaturesData.NeedsAnalysis(row, AnalysisFeature.Signature(track)),
            ["attempts"] = data?.AnalysisAttempts, ["failed"] = row?.Failed,
            ["legacyResult"] = row is not null && row.AnalyzerVersion < AnalysisFeature.AnalyzerVersion,
            ["thresholds"] = new JsonObject { ["VOICE"] = voiceThreshold, ["MOOD"] = moodThreshold, ["GENRE"] = genreThreshold, ["CALMNESS"] = Clap2Model.CalmThreshold },
            ["marginsNotProbabilities"] = a is null ? null : new JsonObject {
                ["VOICE"] = a.Vocal - voiceThreshold, ["MOOD"] = a.Sport - moodThreshold, ["GENRE"] = a.Classical - genreThreshold,
                ["CALMNESS"] = a.Calm is { } ac ? ac - Clap2Model.CalmThreshold : null },
            ["sampleSupportNotProbabilities"] = a is null ? null : new JsonObject { ["VOICE"] = a.VocalSupport, ["MOOD_LOOSE"] = a.SportSupport, ["MOOD_NORMAL"] = a.SportSupport, ["GENRE"] = a.ClassicalSupport, ["CALMNESS"] = a.CalmSupport },
            ["workout"] = new JsonObject {
                ["heuristicNotCalibrated"] = false, ["method"] = a is null ? "unavailable" : "clap2_zero_shot",
                ["score"] = a?.Sport, ["threshold"] = moodThreshold, ["support"] = a?.SportSupport },
            ["calmness"] = new JsonObject {
                ["heuristicNotCalibrated"] = false, ["method"] = a is null ? "unavailable" : "clap2_zero_shot",
                ["score"] = a?.Calm, ["threshold"] = Clap2Model.CalmThreshold, ["support"] = a?.CalmSupport,
                ["excludedBySport"] = a is not null && a.Sport >= moodThreshold },
            // Existing single-segment acoustic proxies, diagnostic only; not calmness inputs.
            ["acousticFeatures"] = data is null ? null : new JsonObject {
                ["usedForCalmness"] = false, ["scope"] = row?.AnalyzerVersion is 5 or 6 or 7 ? "longest_decoded_segment" : "legacy_unspecified",
                ["bpm"] = data.Bpm, ["bpmConfidence"] = data.BpmConfidence, ["loudnessProxy"] = data.Loudness,
                ["loudnessRangeProxy"] = data.LoudnessRange, ["onsetRate"] = data.OnsetRate,
                ["centroidHz"] = data.CentroidHz, ["lowRatio"] = data.LowRatio },
            ["evidence"] = evidence is null ? null : JsonNode.Parse(evidence.ToJson()),
            ["budget"] = new JsonObject { ["additionalSegments"] = 3, ["additionalSeconds"] = 30, ["attemptsPerModulePerSegment"] = 3,
                ["pulseContexts"] = 0, ["pulseSecondsAtMost"] = 0, ["totalSelectedSecondsAtMost"] = 60,
                ["retryBackoffMs"] = new JsonArray(200, 800), ["terminalUntilSignatureVersionChangeOrExplicitReset"] = true }
        };
    }

    public void Recompute()
    {
        bool changed = false;
        lock (_recompute) Db.InTransaction(() => changed = RecomputeCore(Db.AllTracks()));
        if (changed) Online.LibraryRefresh.Soon(library);
    }

    /// <summary>Commit only if the captured recording still matches. Manual edits are applied in the same transaction.</summary>
    public void CommitAnalysis(Track target, FeaturesData data, CancellationToken ct)
    {
        bool changed = false;
        lock (_recompute) Db.InTransaction(() =>
        {
            ct.ThrowIfCancellationRequested();
            var tracks = Db.AllTracks();
            var current = tracks.SingleOrDefault(t => t.Id == target.Id && t.TrackKey == target.TrackKey);
            var path = current is null ? null : library.PathOf(current);
            var file = path is null ? null : new FileInfo(path);
            if (current is null || AnalysisFeature.Signature(current) != AnalysisFeature.Signature(target) || file?.Exists != true ||
                file.Length != target.Size || file.LastWriteTimeUtc.Ticks != target.Mtime)
                throw new InvalidOperationException("Recording changed or offline; analysis not committed");
            Db.SaveFeatures(new FeaturesRow(target.TrackKey, AnalysisFeature.Signature(target), AnalysisVersions.AnalyzerVersion, data.ToJson(), !data.CurrentComplete));
            ct.ThrowIfCancellationRequested();
            changed = RecomputeCore(tracks);
        });
        if (changed) Online.LibraryRefresh.Soon(library);
        ResultsChanged?.Invoke();
    }

    // Caller owns both the recompute lock and the database transaction. A failed
    // result write rolls back the overrides too, including their sync timestamps.
    bool RecomputeCore(IReadOnlyList<Track> tracks)
    {
        Db.Exec("DELETE FROM track_features WHERE analyzer_version < $version", null, ("$version", AnalysisVersions.AnalyzerVersion));
        var features = Db.AllFeatures().ToDictionary(f => f.TrackKey);
        var overrides = Db.TagOverrides().ToDictionary(o => (o.TrackKey, o.Dimension));
        const Sensitivity sensitivity = Sensitivity.NORMAL;
        var tags = new List<(string, string, string, string)>();
        foreach (var t in tracks)
        {
            var classical = ClassicalTitles.Matches(t.Title, t.Album);
            var personal=PersonalResults?.Invoke(t)??new JsonObject();
            var auto = features.TryGetValue(t.TrackKey, out var row) && row.Signature == AnalysisFeature.Signature(t) &&
                FeaturesData.FromRow(row) is { } f
                ? TagClassifier.Classify(f, sensitivity, classical) : new Dictionary<TagDimension, Tag?>();
            foreach (var dimension in Enum.GetValues<TagDimension>())
            {
                var name = dimension.ToString();
                var manual = Tags.Of(dimension, overrides.GetValueOrDefault((t.TrackKey, name))?.Value)?.ToString();
                var learned=Tags.Of(dimension,personal[name]?["value"]?.GetValue<string>())?.ToString();
                if(classical && dimension==TagDimension.GENRE) learned=null;
                var value = manual ?? learned ?? auto.GetValueOrDefault(dimension)?.ToString();
                if (value is null && classical && dimension == TagDimension.GENRE) value = Tag.CLASSICAL.ToString();
                if (value is not null) tags.Add((t.TrackKey, name, value, manual is not null ? "MANUAL" : learned is not null ? "PERSONAL" : "AUTO"));
            }
        }
        var old = Db.AllTags();
        if (old.Sum(x => x.Value.Count) == tags.Count && tags.All(t => old.TryGetValue(t.Item1, out var dims) &&
            dims.TryGetValue(t.Item2, out var v) && v == (t.Item3, t.Item4))) return false;
        Db.ReplaceAllTags(tags);
        return true;
    }

    /// <summary>省略的维度保持不变；null 写带时间戳的恢复自动记录。全部歌曲和维度校验后一次事务保存、重算。</summary>
    public async Task Override(IReadOnlyList<Track> tracks, IReadOnlyDictionary<TagDimension, Tag?> changes, string? reason = null)
    {
        if (reason?.Length > 500) throw new ArgumentException("reason must be at most 500 characters");
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(changes);
        if (tracks.Count == 0) throw new ArgumentException("At least one track is required");
        if (changes.Count == 0) throw new ArgumentException("At least one tag dimension is required");
        var learningGeneration=LearningGeneration?.Invoke()??"";
        var edits = changes.ToArray();
        foreach (var (dimension, tag) in edits)
            if (!Enum.IsDefined(dimension) || tag is { } value && (!Enum.IsDefined(value) || value.Dimension() != dimension))
                throw new ArgumentException("Invalid tag or tag dimension");
        var targets = tracks.Select(t => t is not null ? (t.Id, t.TrackKey) :
            throw new ArgumentException("Track must not be null")).Distinct().ToArray();
        await Task.Run(() =>
        {
            lock (_recompute) Db.InTransaction(() =>
            {
                var current = Db.AllTracks();
                var byId = current.ToDictionary(t => t.Id);
                foreach (var (id, key) in targets)
                    if (!byId.TryGetValue(id, out var track) || track.TrackKey != key)
                        throw new ArgumentException("Unknown or replaced trackId: " + id);
                var keys = targets.Select(t => t.TrackKey).ToHashSet();
                var dimensions = edits.Select(e => e.Key.ToString()).ToHashSet();
                var previous = Db.TagOverrides().Where(o => keys.Contains(o.TrackKey) && dimensions.Contains(o.Dimension))
                    .Select(o => o.UpdatedAt).DefaultIfEmpty().Max();
                // A rapid reset, or an override synced from a clock ahead of us,
                // must be newer than the manual value it clears on other devices.
                var now = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), checked(previous + 1));
                var before = targets.ToDictionary(t => t.TrackKey, t => Explain(byId[t.Id]));
                foreach (var (_, key) in targets)
                    foreach (var (dimension, tag) in edits)
                        Db.SetTagOverride(key, dimension.ToString(), tag?.ToString(), now);
                RecomputeCore(current);
                foreach (var (id, key) in targets)
                    Db.SaveTagReview(key, new JsonObject {
                        ["recordedAt"] = now, ["provenance"] = "manual_correction_not_independent_truth",
                        ["learningGeneration"]=learningGeneration,["learningDevice"]=LearningDevice?.Invoke()??"",["recordingSignature"]=AnalysisFeature.Signature(byId[id]),["explicitCorrections"]=new JsonObject(edits.Select(edit=>new KeyValuePair<string,JsonNode?>(edit.Key.ToString(),JsonValue.Create(edit.Value?.ToString())))),
                        ["reason"] = reason, ["before"] = before[key], ["after"] = Explain(byId[id])
                    }.ToJsonString());
            });
        });
        // The commit succeeded. A broken refresh/event subscriber must not make
        // the caller report a save failure after persisting the whole batch.
        try { await library.RefreshAsync(); }
        catch (Exception e) { Log.Warn("analysis", "标签已保存，刷新失败", e); }
        if (ResultsChanged is { } handlers)
            foreach (Action handler in handlers.GetInvocationList())
                try { handler(); } catch (Exception e) { Log.Warn("analysis", "标签已保存，通知失败", e); }
    }
}
