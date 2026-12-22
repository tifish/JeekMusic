using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;

namespace JeekMusic.Sync;

public sealed partial class WindowsReplicaService
{
    internal const int ConflictChoiceBatchSize = 500;
    internal const int ConflictChoiceMaxPerRequest = 1000;
    const string PeerChoicePrefix = "peer_choice:";

    internal static IReadOnlyList<JsonObject> BuildAllOutgoingConflictChoices(
        WindowsReplicaStore store,
        string mappingId)
    {
        var chosen = store.ListAll("conflict:" + mappingId)
            .Where(r => S(r.Value["choice"]).Length > 0)
            .ToArray();
        var result = new List<JsonObject>(chosen.Length);
        foreach (var (path, row) in chosen)
        {
            result.Add(new JsonObject
            {
                ["path"] = path,
                ["localVersion"] = row["localVersion"]?.DeepClone(),
                ["remoteVersion"] = row["remoteVersion"]?.DeepClone(),
                ["choice"] = S(row["choice"]),
                ["choiceSource"] = S(row["choiceSource"]).Length > 0 ? S(row["choiceSource"]) : "local",
                ["chosenAt"] = N(row["chosenAt"]),
            });
        }
        return result;
    }

    internal static IReadOnlyList<JsonObject> BuildOutgoingConflictChoices(
        WindowsReplicaStore store,
        string mappingId,
        int offset,
        int limit,
        out bool hasMore)
    {
        if (offset < 0) throw new GroupSyncException("invalid_contract");
        var clampedLimit = Math.Clamp(limit, 1, ConflictChoiceMaxPerRequest);
        var all = BuildAllOutgoingConflictChoices(store, mappingId);
        var slice = all.Skip(offset).Take(clampedLimit).ToArray();
        hasMore = offset + slice.Length < all.Count;
        return slice;
    }

    internal static (int Applied, int Staged, bool AllConflictsChosen) ApplyIncomingConflictChoices(
        WindowsReplicaStore store,
        string mappingId,
        string actorDeviceId,
        JsonArray incomingChoices,
        bool peerActive,
        long? nowMsOverride = null)
    {
        var mapping = store.Read("mapping", mappingId);
        if (mapping is null || S(mapping["state"]) == "unbound")
            return (0, 0, false);

        var localRootId = S(mapping["localRootId"]);
        var remoteRootId = S(mapping["rootId"]);
        if (localRootId.Length == 0 || remoteRootId.Length == 0)
            return (0, 0, false);

        var nowMs = nowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var conflictKind = "conflict:" + mappingId;
        var peerChoiceKind = PeerChoicePrefix + mappingId;
        var existingConflicts = store.ListAll(conflictKind).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
        var existingPeerChoices = store.ListAll(peerChoiceKind).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
        var batch = new List<(string Kind, string Key, JsonObject Value)>();
        var peerChoicesToDelete = new List<string>();
        int applied = 0, staged = 0;

        foreach (var node in incomingChoices)
        {
            if (node is not JsonObject item) continue;
            string path;
            try { path = LanFiles.Relative(S(item["path"])); }
            catch (Exception e) when (e is ArgumentException or IOException) { continue; }
            if (path.Length == 0) continue;

            var choice = S(item["choice"]);
            if (choice != localRootId && choice != remoteRootId) continue;

            // Sender's localVersion corresponds to our remoteVersion, and sender's remoteVersion corresponds to our localVersion.
            var expectedLocalVersion = item["remoteVersion"]?.GetValue<string>();
            var expectedRemoteVersion = item["localVersion"]?.GetValue<string>();
            var chosenAt = N(item["chosenAt"]) > 0 ? N(item["chosenAt"]) : nowMs;

            if (existingConflicts.TryGetValue(path, out var conflict))
            {
                var currentLocalVersion = conflict["localVersion"]?.GetValue<string>();
                var currentRemoteVersion = conflict["remoteVersion"]?.GetValue<string>();
                if (!string.Equals(currentLocalVersion, expectedLocalVersion, StringComparison.Ordinal)
                    || !string.Equals(currentRemoteVersion, expectedRemoteVersion, StringComparison.Ordinal))
                    continue;

                if (S(conflict["choice"]).Length > 0)
                    continue;

                conflict["choice"] = choice;
                conflict["choiceSource"] = "peer";
                conflict["chosenByDeviceId"] = actorDeviceId;
                conflict["chosenAt"] = chosenAt;
                batch.Add((conflictKind, path, conflict));
                if (existingPeerChoices.ContainsKey(path)) peerChoicesToDelete.Add(path);
                applied++;
            }
            else
            {
                if (existingPeerChoices.TryGetValue(path, out var existingStaged))
                {
                    var stagedLocal = existingStaged["localVersion"]?.GetValue<string>();
                    var stagedRemote = existingStaged["remoteVersion"]?.GetValue<string>();
                    var stagedChoice = S(existingStaged["choice"]);
                    if (string.Equals(stagedLocal, expectedLocalVersion, StringComparison.Ordinal)
                        && string.Equals(stagedRemote, expectedRemoteVersion, StringComparison.Ordinal))
                    {
                        // Preserve first recorded choice for the same versions.
                        if (stagedChoice.Length > 0) continue;
                    }
                }
                else if (existingPeerChoices.Count + staged >= 100_000)
                {
                    continue;
                }

                var stagedRow = new JsonObject
                {
                    ["path"] = path,
                    ["localVersion"] = expectedLocalVersion is null ? null : JsonValue.Create(expectedLocalVersion),
                    ["remoteVersion"] = expectedRemoteVersion is null ? null : JsonValue.Create(expectedRemoteVersion),
                    ["choice"] = choice,
                    ["choiceSource"] = "peer",
                    ["chosenByDeviceId"] = actorDeviceId,
                    ["chosenAt"] = chosenAt,
                };
                existingPeerChoices[path] = stagedRow;
                batch.Add((peerChoiceKind, path, stagedRow));
                staged++;
            }
        }

        var allChosen = existingConflicts.Count > 0 && existingConflicts.Values.All(r => S(r["choice"]).Length > 0);
        if (applied > 0)
        {
            if (peerActive)
            {
                if (allChosen && S(mapping["lastError"]) is "" or "unconfirmed_files")
                {
                    mapping["lastError"] = "peer_resolving_conflict";
                    mapping["failures"] = 0;
                    mapping["retryAt"] = nowMs + 30_000L;
                    batch.Add(("mapping", mappingId, mapping));
                }
            }
            else
            {
                mapping["failures"] = 0;
                mapping["retryAt"] = 0L;
                if (S(mapping["lastError"]) is "cancelled" or "sync_timeout" or "unconfirmed_files" or "peer_resolving_conflict")
                    mapping["lastError"] = "";
                batch.Add(("mapping", mappingId, mapping));
            }
        }

        if (batch.Count > 0)
            store.PutBatch(batch);

        foreach (var path in peerChoicesToDelete)
            store.Delete(peerChoiceKind, path);

        return (applied, staged, allChosen);
    }

    internal static (int Cleared, bool TriggerSync) ClearConvergedConflictForMapping(
        WindowsReplicaStore store,
        string mappingId,
        string path)
    {
        var mapping = store.Read("mapping", mappingId);
        if (mapping is null || S(mapping["state"]) == "unbound")
            return (0, false);

        var peerChoiceKind = PeerChoicePrefix + mappingId;
        var conflictKind = "conflict:" + mappingId;
        store.Delete(peerChoiceKind, path);

        if (store.Read(conflictKind, path) is null)
            return (0, false);

        store.Delete(conflictKind, path);
        var remaining = store.Count(conflictKind);
        var triggerSync = false;
        if (remaining == 0)
        {
            mapping["failures"] = 0;
            mapping["retryAt"] = 0L;
            if (S(mapping["lastError"]) is "unconfirmed_files" or "peer_resolving_conflict")
                mapping["lastError"] = "";
            store.Put("mapping", mappingId, mapping);
            triggerSync = mapping["paused"]?.GetValue<bool>() != true;
        }
        return (1, triggerSync);
    }

    internal static JsonObject? ConsumeMatchingPeerChoice(
        WindowsReplicaStore store,
        string mappingId,
        string path,
        JsonNode? localVersion,
        JsonNode? remoteVersion)
    {
        var peerChoiceKind = PeerChoicePrefix + mappingId;
        var staged = store.Read(peerChoiceKind, path);
        if (staged is null) return null;
        if (JsonNode.DeepEquals(staged["localVersion"], localVersion)
            && JsonNode.DeepEquals(staged["remoteVersion"], remoteVersion)
            && S(staged["choice"]).Length > 0)
        {
            store.Delete(peerChoiceKind, path);
            return staged;
        }
        return null;
    }

    internal static long CountUnresolvedConflicts(WindowsReplicaStore store, string mappingId)
    {
        long count = 0;
        foreach (var (_, row) in store.ListAll("conflict:" + mappingId))
        {
            if (S(row["choice"]).Length == 0) count++;
        }
        return count;
    }

    internal JsonObject HandleConflictChoices(string actorDeviceId, JsonObject request)
    {
        var remoteLocalRootId = S(request["localRootId"]);
        var expectedLocalRootId = S(request["remoteRootId"]);
        if (remoteLocalRootId.Length == 0 || remoteLocalRootId.Length > 64
            || expectedLocalRootId.Length == 0 || expectedLocalRootId.Length > 64)
            throw new GroupSyncException("invalid_contract");

        var offset = (int)N(request["offset"]);
        var limit = request.ContainsKey("limit") ? (int)N(request["limit"]) : ConflictChoiceBatchSize;
        if (offset < 0 || limit is < 1 or > ConflictChoiceMaxPerRequest)
            throw new GroupSyncException("invalid_contract");

        var incoming = request["choices"] as JsonArray ?? new JsonArray();
        if (incoming.Count > ConflictChoiceMaxPerRequest)
            throw new GroupSyncException("invalid_contract");

        var senderActive = request["mappingActive"]?.GetValue<bool>() == true;
        bool mappingFound = false;
        bool mappingActive = false;
        bool mappingPaused = false;
        bool anyApplied = false;
        bool hasMore = false;
        IReadOnlyList<JsonObject> outgoing = [];
        var toTrigger = new List<string>();

        lock (controlGate)
        {
            var matching = store.Page("mapping")
                .Where(r => S(r.Value["state"]) != "unbound"
                    && S(r.Value["localRootId"]) == expectedLocalRootId
                    && S(r.Value["rootId"]) == remoteLocalRootId
                    && (S(r.Value["remoteDeviceId"]) == actorDeviceId || S(r.Value["peerId"]) == actorDeviceId))
                .ToArray();

            foreach (var (mappingId, row) in matching)
            {
                mappingFound = true;
                var isRunning = running.ContainsKey(mappingId);
                var isPaused = row["paused"]?.GetValue<bool>() == true;
                if (isRunning) mappingActive = true;
                if (isPaused) mappingPaused = true;

                if (incoming.Count > 0)
                {
                    var (applied, _, _) = ApplyIncomingConflictChoices(store, mappingId, actorDeviceId, incoming, senderActive);
                    if (applied > 0)
                    {
                        anyApplied = true;
                        if (!senderActive && !isPaused && !isRunning)
                            toTrigger.Add(mappingId);
                    }
                }

                if (outgoing.Count == 0)
                    outgoing = BuildOutgoingConflictChoices(store, mappingId, offset, limit, out hasMore);
            }
        }

        if (anyApplied) Changed?.Invoke();
        foreach (var id in toTrigger)
        {
            var mappingId = id;
            _ = Task.Run(() => Synchronize(mappingId));
        }

        var choicesArr = new JsonArray(outgoing.Select(item => (JsonNode)item).ToArray());
        return new JsonObject
        {
            ["meshSyncProtocol"] = 1,
            ["mappingFound"] = mappingFound,
            ["mappingActive"] = mappingActive,
            ["mappingPaused"] = mappingPaused,
            ["choices"] = choicesArr,
            ["next"] = offset + choicesArr.Count,
            ["hasMore"] = hasMore,
        };
    }

    internal void OnPeerFileConverged(string remoteDeviceId, string localRootId, string path, string? localVersion, string? remoteVersion)
    {
        if (string.IsNullOrEmpty(remoteDeviceId) || string.IsNullOrEmpty(localRootId) || string.IsNullOrEmpty(path))
            return;

        string normalizedPath;
        try { normalizedPath = LanFiles.Relative(path); }
        catch (Exception e) when (e is ArgumentException or IOException) { return; }

        bool anyCleared = false;
        var toTrigger = new List<string>();
        lock (controlGate)
        {
            foreach (var (mappingId, row) in store.Page("mapping"))
            {
                if (S(row["state"]) == "unbound") continue;
                if (S(row["localRootId"]) != localRootId) continue;
                if (S(row["remoteDeviceId"]) != remoteDeviceId && S(row["peerId"]) != remoteDeviceId) continue;

                var (cleared, triggerSync) = ClearConvergedConflictForMapping(store, mappingId, normalizedPath);
                if (cleared > 0)
                {
                    anyCleared = true;
                    if (triggerSync && !running.ContainsKey(mappingId))
                        toTrigger.Add(mappingId);
                }
            }
        }

        if (anyCleared) Changed?.Invoke();
        foreach (var id in toTrigger)
        {
            var mappingId = id;
            _ = Task.Run(() => Synchronize(mappingId));
        }
    }

    internal async Task<bool> ExchangeConflictChoicesAsync(
        LanPeerClient client,
        JsonObject mapping,
        CancellationToken token,
        bool checkCapability = false,
        bool? localActiveOverride = null)
    {
        var mappingId = S(mapping["mappingId"]);
        var localRootId = S(mapping["localRootId"]);
        var remoteRootId = S(mapping["rootId"]);
        var remoteDeviceId = S(mapping["remoteDeviceId"]).Length > 0 ? S(mapping["remoteDeviceId"]) : S(mapping["peerId"]);
        if (mappingId.Length == 0 || localRootId.Length == 0 || remoteRootId.Length == 0)
            return false;

        try
        {
            if (checkCapability)
            {
                var caps = await client.Call("capabilities", null, token).ConfigureAwait(false);
                if (N(caps["replicaConflictSyncProtocol"]) < 1)
                    return false;
            }

            IReadOnlyList<JsonObject> localChoices;
            bool localActive;
            lock (controlGate)
            {
                localChoices = BuildAllOutgoingConflictChoices(store, mappingId);
                localActive = localActiveOverride ?? running.ContainsKey(mappingId);
            }

            int sendIndex = 0;
            int pullOffset = 0;
            bool peerActive = false;
            bool anyApplied = false;
            bool moreToPull = true;

            for (int page = 0; page < 200; page++)
            {
                token.ThrowIfCancellationRequested();
                var sendBatch = new JsonArray();
                while (sendIndex < localChoices.Count && sendBatch.Count < ConflictChoiceBatchSize)
                {
                    sendBatch.Add(localChoices[sendIndex++].DeepClone());
                }

                var reply = await client.Call("mesh_conflict_choices", new JsonObject
                {
                    ["meshSyncProtocol"] = 1,
                    ["localRootId"] = localRootId,
                    ["remoteRootId"] = remoteRootId,
                    ["mappingActive"] = localActive,
                    ["offset"] = pullOffset,
                    ["limit"] = ConflictChoiceBatchSize,
                    ["choices"] = sendBatch,
                }, token).ConfigureAwait(false);

                peerActive = reply["mappingActive"]?.GetValue<bool>() == true;
                if (reply["choices"] is JsonArray remoteChoices && remoteChoices.Count > 0)
                {
                    lock (controlGate)
                    {
                        var (applied, _, _) = ApplyIncomingConflictChoices(store, mappingId, remoteDeviceId, remoteChoices, peerActive);
                        if (applied > 0) anyApplied = true;
                    }
                }

                pullOffset = (int)N(reply["next"]);
                moreToPull = reply["hasMore"]?.GetValue<bool>() == true;
                if (!moreToPull && sendIndex >= localChoices.Count)
                    break;
            }

            if (anyApplied) Changed?.Invoke();
            return peerActive;
        }
        catch (LanPeerException e) when (e.Code is "unsupported_mesh_operation" or "upgrade_required" or "request_refused")
        {
            return false;
        }
    }

    async Task PushConflictChoicesAsync(string mappingId)
    {
        if (lifetime.IsCancellationRequested) return;
        JsonObject? mapping;
        bool willSync;
        lock (controlGate)
        {
            mapping = store.Read("mapping", mappingId);
            if (mapping is null || S(mapping["state"]) == "unbound") return;
            willSync = mapping["paused"]?.GetValue<bool>() != true;
        }
        var peerId = S(mapping["peerId"]);
        if (peerId.Length == 0 || !app.GroupSync.IsPeerSyncEnabled(peerId)) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var connection = app.GroupSync.PeerConnection(peerId);
            await using var client = app.GroupSync.CreatePeerClient(peerId, connection);
            await ExchangeConflictChoicesAsync(client, mapping, timeout.Token, checkCapability: true, localActiveOverride: willSync).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ArgumentException or InvalidOperationException)
        {
            // Best-effort immediate push; periodic gossip and the next replica round will resync choices.
        }
    }

    internal async Task SyncConflictChoicesWithPeerAsync(
        LanPeerClient client,
        string peerId,
        string remoteDeviceId,
        CancellationToken token)
    {
        JsonObject[] matching;
        lock (controlGate)
        {
            matching = store.Page("mapping")
                .Where(r => S(r.Value["state"]) != "unbound"
                    && (S(r.Value["peerId"]) == peerId || S(r.Value["remoteDeviceId"]) == remoteDeviceId))
                .Select(r => r.Value.DeepClone().AsObject())
                .ToArray();
        }

        foreach (var mapping in matching)
        {
            token.ThrowIfCancellationRequested();
            var mappingId = S(mapping["mappingId"]);
            var beforeUnresolved = CountUnresolvedConflicts(store, mappingId);
            var peerActive = await ExchangeConflictChoicesAsync(client, mapping, token, checkCapability: false).ConfigureAwait(false);
            var afterUnresolved = CountUnresolvedConflicts(store, mappingId);
            if (afterUnresolved < beforeUnresolved && !peerActive && mapping["paused"]?.GetValue<bool>() != true)
            {
                var id = mappingId;
                _ = Task.Run(() => Synchronize(id));
            }
        }
    }
}
