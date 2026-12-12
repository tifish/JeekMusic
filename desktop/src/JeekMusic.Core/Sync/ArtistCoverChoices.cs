using System.Text.Json.Nodes;

namespace JeekMusic.Core.Sync;

/// <summary>Device-local projection of one mesh register per artist. Empty means explicit reset.
/// Missing music keeps its shared reference until the collection is mapped and scanned.</summary>
public sealed class ArtistCoverChoices(IGroupRows rows)
{
    const string Kind = "artist-cover";
    const string Foreign = "foreign:";

    public string? Read(string artistKey) =>
        rows.Read(Kind, GroupUserData.ArtistCoverPrefix + artistKey) is { Length: > 0 } key ? key : null;

    public void Set(string artistKey, string? trackKey) =>
        rows.Put(Kind, GroupUserData.ArtistCoverPrefix + artistKey, trackKey ?? "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public void Migrate(IReadOnlyDictionary<string, string> legacy)
    {
        foreach (var (artist, track) in legacy)
            if (rows.Read(Kind, GroupUserData.ArtistCoverPrefix + artist) is null)
                rows.Put(Kind, GroupUserData.ArtistCoverPrefix + artist, track);
    }

    public void Apply(GroupMutation mutation, Func<string, string?> match)
    {
        var reference = mutation.Payload is null ? null : JsonNode.Parse(mutation.Payload)!.GetValue<string>();
        rows.Put(Kind, mutation.Key, reference is null ? "" : match(reference) ?? Foreign + reference);
    }

    public bool Project(Dictionary<string, GroupSeed> output, IReadOnlyDictionary<string, string> references,
        Func<string, string?> match)
    {
        var resolved = false;
        var after = "";
        while (true)
        {
            var page = rows.Scan(Kind, after);
            if (page.Count == 0) return resolved;
            foreach (var row in page)
            {
                after = row.Key;
                if (row.Key.Length > 4096 || row.Key.Any(char.IsControl)) continue;
                if (row.Value.Length == 0) { output[row.Key] = new(null, row.Cursor); continue; }
                var key = row.Value;
                if (key.StartsWith(Foreign, StringComparison.Ordinal))
                {
                    var pending = key[Foreign.Length..];
                    if (match(pending) is not { } local)
                    {
                        // Keep the projected payload identical when the file later arrives.
                        output[row.Key] = new(GroupUserData.Canonical(JsonValue.Create(pending)));
                        continue;
                    }
                    key = local;
                    rows.Put(Kind, row.Key, local, row.Cursor);
                    resolved = true;
                }
                // An unmapped or offline file is not a reset. Never send a device-local path.
                if (references.TryGetValue(key, out var reference) && GroupUserData.IsCoverReference(reference))
                    output[row.Key] = new(GroupUserData.Canonical(JsonValue.Create(reference)), row.Cursor);
            }
        }
    }
}
