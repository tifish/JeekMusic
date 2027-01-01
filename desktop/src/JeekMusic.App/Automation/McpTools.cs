using JeekMusic.Sync;
using JeekMusic.Analysis;
using System.Text;
using System.Text.Json.Nodes;
using JeekMusic.Core.Queue;
using JeekMusic.Core.Analysis;
using JeekMusic.Infrastructure;
using JeekMusic.Library;
using JeekMusic.Online;
using JeekMusic.UI;
using JeekMusic.Settings;

namespace JeekMusic.Automation;

/// <summary>直接复用 UI 的业务服务；输入输出只用 JSON DOM，发布时无需反射或另一套调试实现。</summary>
public sealed class McpTools
{
    readonly AppServices app;
    readonly AnalysisDiagnosticJob diagnostic = new();
    readonly AnalysisBatchJob analysisBatch = new();

    public McpTools(AppServices services)
    {
        app = services;
        app.OnExit += diagnostic.Dispose;
        app.OnExit += analysisBatch.Dispose;
        app.Player.Error += OnError;
    }

    const string FilterTags = """{"type":"array","maxItems":6,"items":{"type":"string","enum":["SPORT","NON_SPORT","VOCAL","INSTRUMENTAL","CLASSICAL","NON_CLASSICAL","CALM","NON_CALM","CHINESE","NON_CHINESE","ENGLISH","NON_ENGLISH"]}}""";
    const string Page = "\"offset\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":2147483647},\"limit\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":200}";
    const string Ids = "{\"type\":\"array\",\"minItems\":1,\"maxItems\":1000,\"items\":{\"type\":\"integer\"}}";
    const string Positions = "{\"type\":\"array\",\"minItems\":1,\"maxItems\":1000,\"items\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":2147483647}}";
    internal JsonArray Catalog { get; } = BuildCatalog();

    internal static JsonArray BuildCatalog() => new(
        Tool("check_update", "Check CNB and GitHub fixed 'latest' manifests for a newer published Windows x64 ZIP through the same service as Settings (powered by JeekTools.Update), and independently sync the PC's cached Android companion APK to the latest release even when the desktop check has no update or fails. Takes no arguments. Returns current version, release pages, preferred mirror, autoUpdateCheck/autoDownloadUpdates settings, autoUpdateState (phase, ready version, waiting flags), desktop update metadata or desktopError, and local Android companionPackage status.", "", [], openWorld: true),
        Tool("get_mobile_download", "Return the PC-hosted Android APK QR download info used by the desktop Mobile Download dialog (served directly by this PC's LAN service at /download or temporary /d/{token} link). Pass sync=true (default false when probe=false, otherwise syncs if local APK is missing or when sync=true) to check/download the latest Android APK from CNB/GitHub into the PC's local cache before returning serverEnabled, port, bindAddress, downloadUrl, lanUrls, externalUrl, localPackage metadata, and qrPngBase64.", "\"sync\":{\"type\":\"boolean\"},\"probe\":{\"type\":\"boolean\"}", [], readOnly: false, openWorld: true),
        Tool("sync_backups", "List, restore or purge durable backups for one outgoing Windows mappingId. List pages at most 100 retained receipts. Restore/purge requires paused mapping and receipt, checks native directory identity, and reuses conditional file recovery; restore refuses a live file edited since this backup. Purge requires an acknowledged transaction. Never deletes music during unbind. Production and development share this service.", """
        "action":{"type":"string","enum":["list","restore","purge"]},"mappingId":{"type":"string","minLength":32,"maxLength":32},"receipt":{"type":"string","minLength":64,"maxLength":64},"offset":{"type":"integer","minimum":0}
        """, ["action","mappingId"], destructive:true),
        Tool("sync_collections", "Peer-to-peer Mesh folder-name shared music folders. list returns this PC's localRoots, localFolders (all local library folders with per-folder syncEnabled state), cached remoteRoots, aggregated meshFolders across all non-revoked devices, redacted folderCatalog (no local paths or URIs), and local collection bindings. roots requires peerId and fetches that peer's live shared folders. bind requires peerId, rootId (or collectionId) and registered folderId. bind_folder binds a logical folder name to a local directory path and auto-syncs with matching peers. clear_folder unbinds the local path for a collectionId without deleting files. set_folder_sync toggles per-folder local sync participation (folderId, enabled) without deleting files or broadcasting Mesh deletions; unique folders with sync disabled are omitted from Mesh, and same-name folders with sync disabled do not upload or download. unbind requires paused mappingId with no unfinished transactions.", """
        "action":{"type":"string","enum":["list","roots","bind","unbind","bind_folder","clear_folder","set_folder_sync"]},"peerId":{"type":"string","minLength":1,"maxLength":64},"rootId":{"type":"string","minLength":32,"maxLength":32},"collectionId":{"type":"string","minLength":32,"maxLength":64},"folderId":{"type":"integer","minimum":1},"mappingId":{"type":"string","minLength":32,"maxLength":32},"name":{"type":"string","minLength":1,"maxLength":128},"path":{"type":"string","minLength":1,"maxLength":1024},"enabled":{"type":"boolean"}
        """, ["action"]),
        Tool("sync_control", "Control one explicit Windows outgoing file mappingId through the production scheduler. start/resume enables this mapping; sync runs a bounded round, requiring enabled state. pause/cancel persists pause and interrupts only its current network/file work, retaining pending receipts and backups. File comparison uses mtime, size, then last edit, with conditional commits. Cancellation never means a committed file was undone. A prepared receipt whose target was edited after a crash becomes a retained conflict; retry creates a new conditional operation and keeps all backups.", """
        "action":{"type":"string","enum":["start","resume","sync","pause","cancel"]},"mappingId":{"type":"string","minLength":32,"maxLength":32}
        """, ["action","mappingId"]),
        Tool("sync_status", "Read bounded Windows outgoing file mapping diagnostics (at most sixteen retained mappings): peer/group/collection identity, phase, cursor, retry time, last error, pending transactions, total conflicts and unresolvedConflicts. Optional mappingId restricts scope. No credentials or native file identity. An idle state means the last round completed; waiting preserves unfinished work.", """
        "mappingId":{"type":"string","minLength":32,"maxLength":32}
        """, [], true),
        Tool("sync_conflicts", "List, choose one, or batch-choose immutable Windows outgoing file conflict versions for one mappingId. list pages 100 rows (each row includes choiceSource 'local' or 'peer' when chosen). choose requires id, replicaId and version (null selects the captured deletion). choose_all requires side ('local' or 'remote') and marks all currently unchosen conflicts for that mapping in one transaction without overwriting opposite choices. Explicit localDeviceId/remoteDeviceId and localReplicaId/remoteReplicaId identify both PCs; no PHONE semantics. Recorded choices are propagated to the peer via mesh_conflict_choices (capabilities.replicaConflictSyncProtocol=1) so the other PC does not ask again or duplicate transfers while the originating peer is syncing, and converged files clear peer conflicts immediately on file_ack. Reconciliation rechecks both versions and rejects stale intent; first recorded choice wins.", """
        "action":{"type":"string","enum":["list","choose","choose_all"]},"mappingId":{"type":"string","minLength":32,"maxLength":32},"id":{"type":"string","minLength":64,"maxLength":64},"replicaId":{"type":"string","minLength":32,"maxLength":32},"version":{"type":["string","null"],"maxLength":100},"side":{"type":"string","enum":["local","remote"]},"offset":{"type":"integer","minimum":0}
        """, ["action","mappingId"]),
        Tool("sync_peers", "Manage peer-to-peer mesh devices using the production TLS pairing and mesh auto-authorization service. list returns at most 32 redacted peers including directly paired and mesh auto-authorized peers, their source, introducer, authorized status, and syncEnabled toggle. pair requires a single-use jeeklan invitation (sensitive input; never log it) and automatically adopts the mesh key and introduces all known peers in the mesh. set_sync requires peerId and enabled (boolean) to choose which peers to sync with. sync triggers peer-to-peer gossip, CRDT personal-data sync, and learning sync for optional peerId or all sync-enabled peers. forget removes a local peer entry without deleting music. revoke requires deviceId and propagates a revocation tombstone across the mesh. Never outputs tokens or mesh keys.", "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"pair\",\"set_sync\",\"sync\",\"forget\",\"revoke\"]},\"peerId\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":64},\"deviceId\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":64},\"invitation\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":450},\"enabled\":{\"type\":\"boolean\"}", ["action"]),
        Tool("sync_mesh", "Inspect and trigger the built-in decentralized Syncthing-style peer-to-peer mesh sync service (always active by default with no sync groups, coordinator, or global mode/pause toggle; per-peer sync is controlled via sync_peers set_sync). status returns mode=mesh, folderCoverProtocol=1 (collection-relative choices, thumbnails and reset), artistCoverProtocol=1 (per-artist shared track references and reset tombstones), folderPlaybackProtocol=1 (per-folder last track & playback position LWW sync for sync-enabled folders), deviceId, meshId, durable head sequence, register count, storage (rows and bytes for all local sync rows, maxRows and maxBytes null for no global cap, analyzerVersion, cacheBytes and cacheSoftLimitBytes for replaceable analysis and AUTO language registers, cacheEvictions, cacheWritesPaused for low disk space, cacheWriteRetries since launch, cacheProjection=sha256), peer counts, clockAheadMs, and redacted peer list. sync runs bounded gossip + CRDT pull/push + learning delta for optional peerId or all sync-enabled peers. Same service in development and production; no credentials in output.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"sync\"]},\"peerId\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":64}", ["action"]),
        Tool("open_files", "Open existing absolute local audio paths through the same file-association service. Requests playback before reading the first successfully opened file's immediate directory, then displays a session-only temporary folder with supported sibling audio files. No recursive scan, library registration or window activation. Explicit multi-file play order is preserved until a song is played from the folder list. Latest open wins; a late folder result never navigates away from user browsing. Response means scheduled; observe get_diagnostics.externalFiles (opening/loading/ready/failed), song_filter and get_status. Same service in development and production.", "\"paths\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":1000,\"items\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":32767,\"description\":\"Existing absolute local audio file path; directories are not accepted.\"}}", ["paths"]),
        Tool("lan_file_conflicts", "List persistent shared file conflicts (100 per page), open the same comparison window, choose one captured version, or batch-choose all unchosen conflicts (choose_all). local means PHONE, remote means PC. Returns both sizes/modifiedNs/deletion states, sizeComparison (larger/smaller/equal/unavailable) and modifiedComparison (newer/older/equal/unavailable) relative to the other side using exact integers, device, scope, path and immutable conflict id. choose/choose_all record first-writer-wins intent; they do NOT mean files were changed. Foreground phone exchanges conflict status every 2 seconds and sends queued choices immediately; files apply through the reconciler after checking both versions again. Local UI updates on state changes; offline phone leaves choice pending. Stale IDs, changed PC files and opposite concurrent choices are rejected/skipped. Same UI service in development/AOT. No hashes or audio reads for list/choose/choose_all.", "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"choose\",\"choose_all\",\"open\"]},\"id\":{\"type\":\"string\",\"minLength\":64,\"maxLength\":64},\"choice\":{\"type\":\"string\",\"enum\":[\"local\",\"remote\"]},\"offset\":{\"type\":\"integer\",\"minimum\":0}", ["action"]),
        Tool("preference_inventory", "status reads the bounded identity review page; register hashes at most six additional local recordings for explicit identity review, does not ask labels or consume attempt budget; freeze locks complete component-disjoint lists before evaluation: full workout frame 48/12/48; other heads may use compact training12/24/36, development8/sealed24 without requiring workout material. Incomplete identities/components fail closed; no title-based content matching, no component splitting, no inferred answers. Training pilot remains non-independent. Current deterministic sampling deviation is recorded in frozen manifest.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"register\",\"freeze\"]}", ["action"]),
        Tool("preference_data", "Single learning dataset, ready on first use and automatically synced with paired devices using protocol 3. status/list reads counts without private labels. clear (legacy delete) clears only learning answers, batches and candidates and propagates a durable clear boundary; old offline events cannot return. Reuse immediately by labeling again. Library, daily tags, playlists and pairing preserved. export includes private learning labels. dimension changes only the independent question. import_regression requires explicit owner/version confirmation. No create/select or profileId required. capture drains only NEW local explicit manual-correction audit entries (at most six recording hashes), with idempotent generation/device-bound retries; no audio inference. status.dailyFeedback reports pending reasons and self-selection bias.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"list\",\"capture\",\"clear\",\"dimension\",\"import_regression\",\"delete\",\"export\"]},\"path\":{\"type\":\"string\",\"maxLength\":1000}", ["action"], destructive:true),
        Tool("preference_profile", "Deprecated compatibility wrapper for preference_data. Uses the SAME single learning dataset. list returns status; create with personal purpose is an idempotent no-op (name ignored), select accepts only the current internal identifier and never switches. Old identifiers fail explicitly; delete means clear learning data and permits immediate reuse. New callers use preference_data and omit name/profileId. No production tag or playback changes.", "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"create\",\"select\",\"dimension\",\"import_regression\",\"delete\",\"export\"]},\"name\":{\"type\":\"string\",\"maxLength\":80},\"profileId\":{\"type\":\"string\",\"maxLength\":160},\"path\":{\"type\":\"string\",\"maxLength\":1000}", ["action"], destructive:true),
        Tool("preference_batch", "status resumes the current frozen blind batch (at most six), without predictions. prepare hashes at most selected supported local recordings, preserving queue; no audio inference or playback. Unreviewed identity graph yields an explicitly non-independent training pilot; development/sealed test locked. No answers generated, no manual correction import. Head-specific training attempt budgets: MOOD at most48, other heads at most36. Previous incomplete batch resumes. match explicitly checks at most six local candidate files per call/60s, verifies full content SHA-256 across paths, never binds by title, and retains missing references.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"prepare\",\"match\"]}", ["action"]),
        Tool("preference_answer", "Save an explicit HUMAN answer to the active frozen batch; never infer from automatic tags or missing labels. SPORT/NON_SPORT require whole_recording_familiar or listened_full for training. UNCERTAIN/UNRESOLVED/SKIP/WITHDRAWN never become negatives. Withdrawal propagates and invalidates candidates. resolve=true explicitly reviews ALL concurrent heads; ordinary writes reject conflicts. Does not modify daily smart tags or queue.", "\"recordingId\":{\"type\":\"string\",\"minLength\":64,\"maxLength\":64},\"answer\":{\"type\":\"string\",\"enum\":[\"SPORT\",\"NON_SPORT\",\"VOCAL\",\"INSTRUMENTAL\",\"CLASSICAL\",\"NON_CLASSICAL\",\"CALM\",\"NON_CALM\",\"UNCERTAIN\",\"UNRESOLVED\",\"SKIP\",\"WITHDRAWN\"]},\"basis\":{\"type\":\"string\",\"enum\":[\"whole_recording_familiar\",\"listened_full\",\"excerpts_only\",\"unclear\"]},\"reason\":{\"type\":\"string\",\"maxLength\":500},\"resolve\":{\"type\":\"boolean\"}", ["recordingId","answer","basis"]),
        Tool("preference_identity", "Explicit reviewed recording identity: work includes versions/covers, album is release including compilations, artists includes canonical aliases/collaborators/member relations. Exposed recordings never provide independent validation; the self-selected training pilot may use them only as biased candidate training, otherwise they are excluded. Never assume title equality proves content identity. Review affects candidate validity; full cross-pool identity freeze remains required before evaluation.", "\"recordingId\":{\"type\":\"string\",\"minLength\":64,\"maxLength\":64},\"work\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":200},\"album\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":200},\"artists\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":20,\"items\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":100}},\"exposed\":{\"type\":\"boolean\"}", ["recordingId","work","album","artists","exposed"]),
        Tool("preference_training", "Local optional Windows CPU CLAP worker shared with UI/NativeAOT. status/cancel accept action and optional dimension. prepare explicitly downloads official pinned 615 MB weights plus isolated CPU Python dependencies (several GB disk); requires installed Python 3.13+ and FFmpeg. extract resumes pending recordings from the frozen current-stage manifests, max six local recordings per call, 2 threads, 240s, monitored 2 GiB worker; completed vectors resume. train checks explicit training-only material, fixed fold-local PCA2 balanced ridge alpha1; head-specific frozen margins MOOD .25, VOICE/CALMNESS .35, GENRE .4 (not probability). learn/resume orchestrate all four heads, bounded six-recording batches, automatic fixed effect checks, local trusted per-head activation and asynchronous full-library update. downloadConfirmed=true confirms the stated first-download size/use only. status includes learning progress, active versions, coverage and failure v1 (stable code, stage, safe message/nextStep, retryable, dimension, nullable exitCode/workerErrorType, optional expectedSamples/actualSamples, historical, occurredAt); worker errors propagate through orchestration unchanged; no raw exception, paths, labels or credentials; historical missing evidence is history_unavailable; diagnostics returns deployment metadata; activate requires locally verified independent receipts and equivalence, never accepts remote or synthetic artifacts. Insufficient material/failure/cancel remain visible. Sealed labels never in training input; model gates remain locked until validated.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"prepare\",\"extract\",\"regression_extract\",\"train\",\"evaluate\",\"learn\",\"resume\",\"activate\",\"diagnostics\",\"cancel\"]}", ["action"], openWorld:true),
        Tool("preference_conflicts", "Read concurrent training-answer revisions for explicit neutral review. No sealed test answers, raw reason text, paths, credentials or vectors returned. Resolve via preference_answer resolve=true; withdrawal remains non-training.", "", [], true),
        Tool("song_columns", "Read or persist the main song-list column layout without activating or navigating the window. status/save accept only action; save checkpoints the current layout.  set requires tag and at least one of visible/width/order; width is 64-3000 DIPs, order is zero-based across all columns. Title cannot be hidden. Retired Tags summary column is absent and rejected. Four dimension columns keep single-click correction. Returns actual columns, persisted status and native header-menu open/check states; menu uses StaysOpenOnClick for continuous toggles, closes by normal outside/Escape behavior. Same service as UI in daily/NativeAOT builds. No playback, tag or music writes.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"set\",\"save\"]},\"tag\":{\"type\":\"string\",\"enum\":[\"Title\",\"Artist\",\"Album\",\"Duration\",\"FileName\",\"Modified\",\"Format\",\"Mood\",\"Voice\",\"Genre\",\"Calmness\"]},\"visible\":{\"type\":\"boolean\"},\"width\":{\"type\":\"number\",\"minimum\":64,\"maximum\":3000},\"order\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":10}", ["action"]),
        Tool("song_filter", "Read/set the current persisted song-list filter using the UI service. status accepts only action and paging; set requires annotation and/or tags. annotation: all/manual/unannotated, mutually exclusive; omitted fields retain current selections, tags=[] clears dimension filters. CHINESE/NON_CHINESE and ENGLISH/NON_ENGLISH are independent actual vocal-language pairs from committed audio recognition or explicit correction; mixed languages can match both positives. Unknown, missing, stale and instrumental results match NONE of these four filters, including negatives. Never infer language from titles, artists or lyrics. Use singing_language to analyze/correct. MANUAL means any current effective manual value across four dimensions, even equal to AUTO; unannotated is its complement, including unanalyzed songs. Audit history and sealed learning answers never count. Combines with current source/search/tags before sorting/virtualization; no playback or label writes. Returns readiness, source, annotation, tags, full current row count and paged available tracks. A computing response has ready=false; read status again after refresh. Paired Android devices exchange automatic/manual language evidence and restore-auto tombstones through LAN metadata v1, including metadata-only polling; size, duration and CUE start must match. This extension does not use the legacy directory adapter or synchronize filter preferences. Daily/NativeAOT identical.", "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"set\"]}," + Page, ["action"]),
        Tool("singing_language", "Read, prepare, analyze, cancel or explicitly correct actual vocal languages through the same production UI service. status accepts optional trackIds and paging; includes committed languages, source, sample evidence and readiness. prepare requires downloadConfirmed=true on first use: downloads a SHA256-pinned 78 MB multilingual Whisper tiny model; CPU runtime ships with both daily and NativeAOT packages. start requires scope library/current_list/track_ids (track_ids requires trackIds); current_list captures available visible-source tracks before virtualization and rejects computing/empty lists. Missing results analyzed; force=true redoes automatic evidence and retains manual overrides. At most three nonoverlapping 20s audio samples per logical/CUE track, 2 CPU threads, 120s per-track cooperative budget. CLAP2-XXS vocal support, unrestricted language detection, confidence and transcript support gates; tiny speech model on singing is heuristic, not calibrated truth. Low evidence becomes unknown. No transcript persisted, audio upload, playback, audio-file write or learning answer. set requires trackIds and value CHINESE/ENGLISH/CHINESE_ENGLISH/OTHER/INSTRUMENTAL/UNKNOWN/AUTO; atomic manual override, AUTO restores underlying current automatic evidence. Unknown/instrumental excluded from all four language filters; zh/yue count Chinese, en English. Mixed both positive, neither corresponding negative. Status exposes model/task errors; completed commits survive cancellation. libraryCoverage reports all-library current valid/pending and known/unknown/instrumental/manual/automatic counts independent of trackIds and paging. Task total/processed/failed are current-process progress, not library completion. Desktop automatically fills missing/stale results on startup, library changes and restored analysis conditions, following analysisMode (PluggedIn/Always/Manual) and pausing for fullscreen applications. First-use model preparation is automatic when allowed; explicit prepare/start retains downloadConfirmed. resumesAfterRestart=true when desktop automation is enabled: the queue is rebuilt from committed results, not saved task counters. automation reports enabled, analysisMode, reason, active, suppressedUntilRestart, modelDownload, retrySeconds, nextRetryAt and restartPolicy. Failures retry after 300 seconds; valid unknown/instrumental/manual results are complete. cancel suppresses automatic work until an explicit start/prepare or restart; policy pauses resume automatically. Android recognition stays manual. Daily/NativeAOT identical.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"status\",\"prepare\",\"start\",\"cancel\",\"set\"]},\"scope\":{\"type\":\"string\",\"enum\":[\"library\",\"current_list\",\"track_ids\"]},\"trackIds\":" + Ids + ",\"value\":{\"type\":\"string\",\"enum\":[\"CHINESE\",\"ENGLISH\",\"CHINESE_ENGLISH\",\"OTHER\",\"INSTRUMENTAL\",\"UNKNOWN\",\"AUTO\"]},\"downloadConfirmed\":{\"type\":\"boolean\"},\"force\":{\"type\":\"boolean\"}," + Page, ["action"], openWorld:true),
        Tool("checkpoint_client", "Capture the current queue entries/manual flags, committed source/anchor, shuffle/repeat and current position through the same QueuePersistence service as shutdown; flush current device-local settings, current window bounds/state, navigation target, expanded/collapsed folders, splitter/lyrics layout and column layout through the same Shell persistence as normal exit. No playback, volume, queue, source handoff or tag changes. Useful immediately before a controlled client restart; subsequent user edits remain live and require a fresh checkpoint. Does not export data or write media/library roots.", "", []),
        Tool("get_status", "Read current playback, queue summary and library scan state. idle means no loaded audio stream and may retain a paused track/queue/position after output release. Playback commands are asynchronous; poll this tool to observe the result.", "", [], true),
        Tool("fetch_resources", "Start/status/cancel the same missing-resource batch as the song list menu. start requires kind (covers/lyrics) and scope (current_list/track_ids); track_ids additionally requires trackIds (1-1000), current_list rejects trackIds. current_list captures ALL available rows in the current filtered/source result, including virtualized rows, with the existing search 200-song cap; rejects a computing or empty list. Range is frozen before work; navigating later cannot change it. Existing local/cache resources take priority; no forced overwrite. Covers deduplicate albums and may fill missing album-member artwork using existing save policy; existing same-name .lrc files are used directly without online lookup, and when lyricsSaveLocation is Embed they are embedded into non-CUE audio files and deleted after successful write (deferred while playing; kept on write failure), while other existing local/cache lyrics are skipped. Uses current save settings (may embed/modify audio); never changes save preferences or enables online access. Online access for this kind must already be enabled. One batch across UI/MCP; rejects reentry including pending UI confirmation. Returns immediately; status reports preparing/running/cancelling/completed/cancelled/failed, captured targetSongCount and deduplicated totalUnits/processedUnits/savedUnits/failedUnits. cancel is cooperative and does not roll back completed writes. status/cancel accept only action. No playback or navigation changes.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"start\",\"status\",\"cancel\"]},\"kind\":{\"type\":\"string\",\"enum\":[\"covers\",\"lyrics\"]},\"scope\":{\"type\":\"string\",\"enum\":[\"current_list\",\"track_ids\"]},\"trackIds\":" + Ids, ["action"], destructive: true, openWorld: true),
        Tool("folder_cover", "Read or change a library folder cover for the navigation tree and list header. folderId from list_folders, optional dir from search_tracks (empty for root). status/reset take no source. set requires exactly one of trackId with artwork in this folder or descendants, or imagePath to an absolute local JPEG, PNG or WebP up to 20 MiB. Stores a thumbnail, never alters music files. Choices and resets sync via mesh folderCoverProtocol=1 for mapped folders. Missing tracks use the synced thumbnail. Returns folderCoverProtocol, waitingForTrack, mode (auto, track, image), automatic, selectedTrackId, effectiveTrackId and hasCover. When hasCover is false, the UI displays the default song sleeve colored by folder name.",
            """
            "action":{"type":"string","enum":["status","set","reset"]},"folderId":{"type":"integer","minimum":1},"dir":{"type":"string","maxLength":32767,"description":"Relative subdirectory or empty for root. Synced by collection and relative path."},"trackId":{"type":"integer","minimum":1},"imagePath":{"type":"string","minLength":1,"maxLength":32767,"description":"Local PC file for import. Only the thumbnail is shared."}
            """, ["action","folderId"]),
        Tool("artist_cover", "Read or change an artist avatar shared by the artist list, header and pinned navigation entries. Selection and reset sync per artist through mesh artistCoverProtocol=1. Tracks require a shared collection mapping. Unmapped choices stay local. A missing shared track retains its preference until mapped and scanned. artistKey comes from search_tracks.artistKeys (empty string for unknown). status and reset require artistKey and accept no trackId. set requires a trackId with available artwork. Omit artistKey only for a single artist. For collaborations specify one of the track’s artistKeys. Returns automatic, selectedTrackId and effectiveTrackId (null when unavailable), artistCoverProtocol and waitingForTrack (a choice without a matching local artist track). Missing choices fall back to automatic artwork. No music writes or downloads.",
            """
            "action":{"type":"string","enum":["status","set","reset"]},"artistKey":{"type":"string","description":"Required except when setting a single-artist track. Use an empty string for unknown artist."},"trackId":{"type":"integer","minimum":1,"description":"Required for set only. Uses this song's existing artwork."}
            """, ["action"], minProperties: 2),
        Tool("search_tracks", "Search using the UI library matching and sorting services. Empty query lists all tracks. Uses saved sorting, or file modification time newest first without a preference; sort/reverse override this query only. Invalid dates stay last; equal dates keep file/CUE order. CHINESE/NON_CHINESE and ENGLISH/NON_ENGLISH filter actual vocal languages from audio or manual correction, never title text; mixed languages can match both positives. Missing/unknown/stale/instrumental results match neither positive nor negative language filters. Use singing_language for recognition/correction. Filters combine with AND; optional tags (up to six, one per dimension) use the UI tag filter; omitted/empty tags means no tag filtering and never changes saved UI preferences. Sorting precedes pagination. Returns dir (relative parent directory for folder_cover), mtimeUtcTicks, modifiedUtc (ISO UTC or null) and modifiedLocal (local display or em dash). Pages default to 50, max 200.",
            "\"tags\":" + FilterTags + ",\"query\":{\"type\":\"string\",\"maxLength\":1000},\"folderId\":{\"type\":\"integer\"},\"artistKey\":{\"type\":\"string\"},\"albumKey\":{\"type\":\"string\"},\"sort\":{\"type\":\"string\",\"enum\":[\"FileName\",\"Modified\",\"Title\",\"Artist\",\"Album\",\"Duration\",\"Format\"],\"description\":\"Optional per-query sort, same values as UI settings. Modified is file mtime newest first.\"},\"reverse\":{\"type\":\"boolean\",\"description\":\"Reverse base order; Modified becomes oldest first, unknown dates still last. Defaults to saved direction, or false when sort is supplied. Does not save a preference.\"}," + Page, [], true),
        Tool("edit_file_tags", "Write selected embedded tags in one library file (MP3, FLAC, Ogg/Opus, M4A). Excludes CUE and temporary tracks. Omit unchanged fields, use empty text or null numbers to clear. Preserves mtime. Returns refreshed track. Separate from smart tags.", """
        "trackId":{"type":"integer","minimum":1},"title":{"type":"string","maxLength":4096},"artist":{"type":"string","maxLength":4096},"album":{"type":"string","maxLength":4096},"albumArtist":{"type":"string","maxLength":4096},"genre":{"type":"string","maxLength":4096},"year":{"type":["integer","null"],"minimum":1000,"maximum":9999},"trackNo":{"type":["integer","null"],"minimum":1,"maximum":65535},"discNo":{"type":["integer","null"],"minimum":1,"maximum":65535}
        """, ["trackId"], destructive: true, minProperties: 2),
        Tool("get_track", "Read metadata, titleTag and artistTag (before filename inference), albumArtist, fileTagsSupported (format and library eligibility), stable key, path, committed smart tags and tagSources (AUTO/MANUAL/PERSONAL, null without a result), and cached file mtime: mtimeUtcTicks (.NET UTC ticks), modifiedUtc (ISO UTC or null), modifiedLocal (local date/time or em dash). No file metadata read or rescan.", "\"trackId\":{\"type\":\"integer\"}", ["trackId"], true),
        Tool("analyze_tracks", "Bounded production v7 CLAP2-XXS QInt8 ONNX analysis and atomic feature/automatic-tag commits for 1-20 distinct explicit trackIds. start requires trackIds; optional budgetSeconds 15-180 (default 60) bounds the ENTIRE batch. force=false skips current complete v7 results; force=true performs fresh full analysis. Same TrackAnalyzer and manual/title priority as background work. Per track at most 3 initial plus up to 3 additional 10-second 32 kHz body-extension segments (at most 60 selected seconds, 180 decoded with bounded retries); per-module max 3 attempts. No full-library scope. Offline/stale recordings rejected before start and checked again before each commit. Returns immediately, one batch, reentry rejected; status/cancel accept only action. status includes per-track outcomes and workout availability. Cooperative cancel/deadline retains completed commits and leaves an unfinished track's old result intact. No audio output, file/metadata writes, manual overrides, preferences or queue changes. Same capability in daily/NativeAOT builds.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"start\",\"status\",\"cancel\"]},\"trackIds\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":20,\"items\":{\"type\":\"integer\"}},\"budgetSeconds\":{\"type\":\"integer\",\"minimum\":15,\"maximum\":180},\"force\":{\"type\":\"boolean\"}", ["action"]),
        Tool("diagnose_analysis", "Opt-in local production-equivalent v7 CLAP2-XXS QInt8 ONNX diagnostics (schema analysis_diagnostics_v2), no audio output, audio files, cache/tag writes or network. start requires exactly one explicit trackId and optional budgetSeconds (15-180, default 60). At most one job, 3 initial plus at most 3 additional 10-second 32 kHz body-extension segments (at most 60 selected seconds, 180 decoded with bounded retries); per-module max 3 attempts. Reentry rejected. Returns immediately. status reads metadata, model SHA-256 and production v7 evidence; result requires segmentIndex and returns that interval's CLAP2 zero-shot scores, production onset envelope, spectral onset strengths/intervals, and 40-240 BPM lag candidates with quarter persistence. Half/double tempo alternatives are exposed without choosing one. Correlations/peak ratios are not probabilities or annotated beats. cancel cooperatively stops at segment/decode boundaries, discards partial results. Deadline yields budget_exhausted. Offline/stale recording changes are rejected. Only one in-memory result retained until next start/exit, no library scan. status/cancel accept only action; result only action/segmentIndex. Does not change playback, filters or analysis preferences. Shared in daily/NativeAOT builds.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"start\",\"status\",\"result\",\"cancel\"]},\"trackId\":{\"type\":\"integer\"},\"budgetSeconds\":{\"type\":\"integer\",\"minimum\":15,\"maximum\":180},\"segmentIndex\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":5}", ["action"]),
        Tool("explain_analysis", "Read committed automatic versus final tags, manual/title rule priority, versions (analyzer 7 / rules 11), model id, completeness, per-segment evidence, calibrated threshold margins (not probabilities), extra sampling reasons and bounded retry budget. Only current v7 CLAP2-XXS evidence is usable. Earlier caches are removed. Missing results stay pending under the existing analysis policy. In v7, VOICE/GENRE/MOOD/CALMNESS use CLAP2-XXS QInt8 zero-shot prompt-difference scores (CALM excluded when SPORT; classical title rescue preserved). Workout uses fixed policy; the sensitivity parameter is unsupported and rejected by Schema. Optional includeReviews returns at most the latest 100 local correction audit records; snapshots are review evidence, not independent ground truth. Never decodes audio or changes state. Use diagnose_analysis for explicit bounded fresh per-segment CLAP2/rhythm diagnostics; these are not cached features.",
            "\"trackId\":{\"type\":\"integer\"},\"includeReviews\":{\"type\":\"boolean\"}", ["trackId"], true),
        Tool("set_smart_tags", "Correct smart tags for 1–1000 library trackIds, including offline songs, using the same atomic batch service as the full UI dialog, inline four-row right-click correction panel and single-cell options menu. Provide at least one of mood/voice/genre/calmness; CALMNESS is independent of workout; CALM means quiet listening character and NON_CALM means not quiet, not system volume; omitted dimensions remain unchanged (including sync timestamps). A concrete value sets a manual override even when equal to automatic; AUTO restores automatic using a timestamped null sync record. Validates all songs/values before writing; failures roll back the entire batch and computed tags. Saves an atomic local before/after review snapshot with optional reason (not independent truth). Awaits one recomputation and sync notification; returns committed tags/tagSources for distinct tracks. Also queues exactly the explicitly changed dimensions as self-selected learning feedback (track_tag_feedback, never fabricated full-listen confirmation); AUTO withdraws only its daily-correction learning source. Missing/offline identity remains pending without blocking manual tags; no old audit history or sync replay becomes a new answer. An existing main list selects the nearest surviving song after the FIRST target in pre-save list order (then previous/anchor at the tail), preserving its viewport and playback queue; stale user selection/view changes cancel this one-shot UI continuation. Without a main window no UI is created. Does not analyze audio, change file metadata or start playback.",
            "\"trackIds\":" + Ids + ",\"mood\":{\"type\":\"string\",\"enum\":[\"SPORT\",\"NON_SPORT\",\"AUTO\"]},\"voice\":{\"type\":\"string\",\"enum\":[\"VOCAL\",\"INSTRUMENTAL\",\"AUTO\"]},\"genre\":{\"type\":\"string\",\"enum\":[\"CLASSICAL\",\"NON_CLASSICAL\",\"AUTO\"]},\"calmness\":{\"type\":\"string\",\"enum\":[\"CALM\",\"NON_CALM\",\"AUTO\"]},\"reason\":{\"type\":\"string\",\"maxLength\":500}", ["trackIds"], minProperties: 2),
        Tool("play_tracks", "Play trackIds in order starting at startIndex (default 0). Preserves pending manually queued songs, like the UI. Validates all tracks before changing playback. Playback starts reveal the current song once in an existing visible song list containing it and in an open queue; never navigate or change selection. Fully visible rows keep their scroll position; offscreen or clipped rows center in the data viewport, clamped at list edges. See get_diagnostics.songVisibility/queueVisibility.",
            "\"trackIds\":" + Ids + ",\"startIndex\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":999},\"shuffle\":{\"type\":\"boolean\"}", ["trackIds"]),
        Tool("playback", "Control playback. toggle uses the same PlayPause service as unmodified Space in the main/mini player; it pauses/resumes without clearing track/queue/position. Explicit pause closes the stream and restores owned temporary Windows formats, retaining track/queue/position; resume rematches shared automatic format before continuing. Internal track/rebuild pauses do not restore. seek uses seconds relative to the current track, including CUE tracks; requires seekable loaded audio or a retained released-pause track (paused seeking does not open output). Preserves play/pause and clamps the endpoint to 1s before track end to avoid seeking into EOF. next/previous start playback even when paused, after a valid target or restart is accepted and output safety checks pass; they never acknowledge hardware-volume confirmation. previous restarts the current track if past 3 seconds. Explicit seek also restores visible timed lyrics following, even during manual browsing. Start/resume/navigation reveal the current song once in an existing visible list containing it and in an open queue; no navigation, selection change or progress following. Fully visible rows keep their scroll position; offscreen or clipped rows center in the data viewport, clamped at list edges. See get_diagnostics.songVisibility/queueVisibility. next/previous resolve any latest pending displayed-list handoff from captured memory before navigation; current track/position are retained until navigation. Manual pending songs have priority. Returns an immediate state snapshot.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"resume\",\"pause\",\"toggle\",\"next\",\"previous\",\"seek\"],\"description\":\"toggle shares unmodified main/mini player Space semantics and retains track/queue/position. pause restores owned temporary formats; resume rematches before continuing. next/previous start playback after successful navigation, including when paused; previous restarts after 3 seconds. Output safety gates still apply; navigation never acknowledges hardware-volume confirmation. seek preserves play/pause. next/previous first resolve any latest pending displayed-list handoff using captured memory; pending manual entries have priority. Successful starts keep fully visible rows in place or center offscreen/clipped rows within list edges, without navigation or selection changes.\"},\"seconds\":{\"type\":\"number\",\"minimum\":0,\"maximum\":31536000,\"description\":\"Absolute seconds from the current track/CUE start; requires loaded seekable audio or a retained released-pause track; paused seek does not open output. An accepted seek immediately restores visible timed lyrics following. Values beyond duration fail; the endpoint is clamped to max(0, duration - 1 second).\"}", ["action"]),
        Tool("get_queue", "Read the actual play order, zero-based indices, current index and manual entries. Includes read-only sourceState: committed/pending context, handoff revision/status and history-only sourceAnchorIndex. Paginated; does not resolve a pending handoff.", Page, [], true),
        Tool("edit_queue", "Edit the queue: add/next require trackIds, remove/jump require index, move requires index and toIndex; clear needs no other arguments. Indices are zero-based. Adding to an empty queue starts playback, like the UI. Playback starts/jumps share the UI one-shot current-row reveal: fully visible rows keep position; offscreen or clipped rows center, clamped at list edges. No navigation or selection change.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"add\",\"next\",\"remove\",\"jump\",\"move\",\"clear\"]},\"trackIds\":" + Ids + ",\"index\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":2147483647},\"toIndex\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":2147483647}", ["action"]),
        Tool("set_play_mode", "Set shuffle and/or repeat (off, all, one).", "\"shuffle\":{\"type\":\"boolean\"},\"repeat\":{\"type\":\"string\",\"enum\":[\"off\",\"all\",\"one\"]}", []),
        Tool("set_volume", "Set the current physical endpoint master volume (0–100) in both modes, affecting other apps on that endpoint. Never persisted/restored. muted controls this player only. Unavailable endpoint writes fail; mute-only remains supported.",
            "\"volume\":{\"type\":\"number\",\"minimum\":0,\"maximum\":100,\"description\":\"Current endpoint master volume; requires volumeAvailable. No saved mode value.\"},\"muted\":{\"type\":\"boolean\",\"description\":\"Mute only Jeek Music; never writes endpoint or session mute.\"}", []),
        Tool("get_output", "Read output selection, volume safety and real audioFormat diagnostics: source precision/layout, client stream, actual endpoint valid/container bits and layout, Windows mix format, driver-supported complete tuples and conversion/failure details. temporaryFormat reports per-endpoint baseline/applied ownership, released-pause state and guarded restoration results. audioFormat/sampleRate.outputState is idle (no loaded output), pending (reload/safety gate), or active (loaded stream, not necessarily playing). While idle, actualDevice/actualRate are null and applied/resampled are false; windowsDeviceDefault/windowsMix remain device configuration, not playback output. displaySummary matches the UI: idle shows source rate and output-idle text without a conversion arrow; loaded playback retains real conversion/warning details. Never infers device bits from a float client stream. Complete Windows endpoint IDs (including redirected Remote Audio) are opaque and preserved. volumeState.diagnostic includes the attempted endpoint ID on resolution errors; unavailable format negotiation does not imply shared playback is unavailable.", "", [], true),
        Tool("set_output", "Select device and/or exclusive mode; automaticFormat controls SHARED automatic complete-format matching (rate, effective precision and known source layout). Disabled leaves the current Windows format unchanged immediately; any owned temporary format restores at explicit pause/end/release. Enabling while paused only stores preference. Exclusive has one mode and always negotiates automatically without changing the saved shared preference. Shared matching changes the actual endpoint format and affects other apps; explicit pause/end/exit, device release or entering exclusive restores the captured pre-write device/mix baseline only while both still match our last application. External edits are respected. Writes are independently read back through IPropertyStore and IAudioClient; failures preserve usable output and report diagnostics. Changes persist and retain the current position/pause state. Exclusive volume safety gates still apply.",
            "\"device\":{\"type\":\"string\",\"minLength\":1,\"description\":\"Exact ID from get_output.devices, or auto for the multimedia default. Preserve the complete opaque ID, including remote endpoints; do not synthesize a local prefix.\"},\"exclusive\":{\"type\":\"boolean\"},\"automaticFormat\":{\"type\":\"boolean\",\"description\":\"Shared automatic device format matching; false does not immediately change Windows format; owned temporary format restores on pause/end/release. Paused enable does not write. In exclusive mode switch to shared first or include exclusive:false.\"}", []),
        Tool("list_playlists", "List playlists with local IDs, stable UIDs and names. Paginated.", Page, [], true),
        Tool("get_playlist", "Read playlist entries in manual order, including unavailable entries. Indices are zero-based. Paginated.", "\"playlistId\":{\"type\":\"integer\"}," + Page, ["playlistId"], true),
        Tool("edit_playlist", "Create/rename/delete/add/remove/move a playlist. create requires name; other actions require playlistId; rename requires name; add requires trackIds; remove/move require positions; move also needs target (index before moving). Changes persist and use normal sync events. Deleting removes only the playlist, never music files.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"create\",\"rename\",\"delete\",\"add\",\"remove\",\"move\"]},\"playlistId\":{\"type\":\"integer\"},\"name\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":200},\"trackIds\":" + Ids + ",\"positions\":" + Positions + ",\"target\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":2147483647}", ["action"], destructive: true),
        Tool("lan_sync_status", "metadataSync reports per-paired-device current-process state requests, successful TLS response writes, service failures, last request/response times, peer app version, language extension support, peer exported language track count and last sent language track count. New Android background sync exchanges user metadata even with unchanged file checkpoints, subject to Android scheduling, pairing, sync cancellation and network policy; its coverage UI counts committed imported results separately from local task progress. Written responses do not acknowledge Android import or UI display; file sync and protocolFailures are not metadata exchange proof. No track references or credentials retained. Read userDataSyncReady (the startup user-data merge service; false yields transient busy for state, never a permission denial). Read automatic Windows firewall state/message/program/actual port/local and remote scope/profiles/owned and active rule counts/profile policy, separately from listener status. reachability is always not_verified, including configured rules. Read fileProtocol=3 size+mtime-exact comparison, fileSync.admissionWaitMs (1000 ms maximum authenticated file-work admission wait; one file worker), cumulative metadataObservations/hashBytes/transferBytes (hashBytes remains zero across scanning, transfer, commit and recovery), contentHashing=false, hashPurpose=none, fileWatch revision hints and authenticated peer-reported schedules (trigger, dirty/running/paused/cancelled/backoff/lastSuccess/nextReconcile, device-local wifiOnly/waitingForWifi from the last authenticated report; these are not live network observations; state can report reading_baseline, pc_scan, reading_manifest, local_recovery, phone_scan, reconciling or waiting_for_background; a background handoff is not a user cancellation). Read v4 bounded security counters, active connections/tasks, authorizationPolicy=paired_all, compatibility permissions (all true for paired devices), expiry/migration and budgets (including deviceAuthenticatedConnections=12; global authenticated=32 and per-source=16 remain enforced; no secrets). Read LAN sharingMode=library, libraryFolderCount (registered music folders), sharedFolderCount (automatically shared while service is running, including offline folders; zero when stopped), root IDs, permanent revocation and availability, addresses, port, invitationActive (no credential) and paired device IDs. All registered folders are automatically shared; no per-folder switch. Never returns invitations, tokens or private keys. Uses the production service.", "", [], true),
        Tool("lan_sync_control", "Control the production LAN sync service: start/stop, invite, revoke, authorize, configure, firewall_repair or cancel_task. Firewall lifecycle is automatic on start/stop: exact current EXE, actual TCP listener port and bind address, Domain/Private/Public profiles, any remote source for non-loopback binds (LAN and existing public TCP forwarding). Loopback needs no inbound rule. Only verifiably app-owned rules in this data-directory/current-user group are updated/removed, including stale upgrade paths. firewall_repair retries the same business service and may request Windows UAC for the narrow helper; the player is not elevated. Firewall status is separate from listener status and does not prove reachability. No NAT/router/UPnP changes. cancel_task requires jobId from status.tasks; cancels only that bounded plan task, retaining credentials and independent local learning. configure requires stopped service, bindAddress IPv4 and port 1–65535. Pairing grants all existing sync capabilities (read music, user/learning data, bounded file write/delete, learning management and component download). Existing valid paired credentials normalize to all capabilities without re-pairing. authorize and invite permissions are retired and explicitly rejected: omit permissions and use revoke to remove access. credentialDays remains ignored. Download consent still applies to the first actual download. Re-pair rotates credentials. No MCP network bridge. Enabling the service automatically shares all registered library music folders; newly added folders join automatically, never their parent folders or arbitrary disk paths. start accepts optional port (0 selects an available port, default saved port or 39843). Deprecated share requires folderId and only returns the existing automatic root while the service is running; it never starts the service. Deprecated unshare is always rejected with an explicit error: stop the service to disable all sharing. invite requires host and an already running service; it never enables a stopped service. includeQr=true returns sensitive in-memory qrPngBase64 after phone-host validation. A five-minute single-use TLS-pinned invitation may be created with zero shared folders when the library is empty. Android can refresh without re-pairing. Removing a registered folder permanently revokes its old root/plan; row ID reuse never retargets it. Legacy ID-only/revoked grants are never rebound. Invitation and QR are sensitive: do not log, publish or screenshot. Windows firewall setup failures/UAC refusal/managed-policy restrictions are reported in status.firewall.",
            "\"action\":{\"type\":\"string\",\"enum\":[\"start\",\"stop\",\"share\",\"unshare\",\"invite\",\"revoke\",\"authorize\",\"configure\",\"firewall_repair\",\"cancel_task\"],\"description\":\"Pairing grants all capabilities. authorize is retired and rejected; use revoke. start shares registered library roots. share is a deprecated lookup; unshare is rejected; use stop.\"},\"port\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":65535},\"folderId\":{\"type\":\"integer\"},\"host\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":253},\"includeQr\":{\"type\":\"boolean\",\"description\":\"Return sensitive in-memory QR PNG; rejects loopback/unspecified/broadcast/multicast endpoints. Never log or screenshot.\"},\"deviceId\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":64}", ["action"]),
        Tool("lan_file_backups", "Local administrator recovery for bounded bidirectional file backups. list returns up to 100 receipts with root/path and retained bytes. restore requires stopped LAN service and unchanged live result; conditionally restores a verified original, retains the replaced result, and never changes sync baselines. purge requires stopped service and peer-acknowledged receipt; removes only that verified backup. Remote clients cannot call this tool. No recursive deletion, invitations or tokens.", "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"restore\",\"purge\"]},\"receipt\":{\"type\":\"string\",\"minLength\":64,\"maxLength\":64},\"offset\":{\"type\":\"integer\",\"minimum\":0}", ["action"], destructive:true),
        Tool("list_folders", "Read library folders, IDs, paths, availability, and per-folder local Mesh syncEnabled/boundToMesh state.", "", [], true),
        Tool("add_folder", "Schedule adding and scanning an existing absolute local folder. If it contains registered child folders, replaceChildren must explicitly be true. Work runs in the normal library queue; response means queued, not completed.",
            "\"path\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":32767},\"replaceChildren\":{\"type\":\"boolean\"}", ["path"]),
        Tool("remove_folder", "Schedule removing a folder from the library; never deletes music files. Response means queued, not completed.", "\"folderId\":{\"type\":\"integer\"}", ["folderId"], destructive: true),
        Tool("rescan_library", "Schedule incremental scan (default) or full rebuild (full=true) in the normal library work queue. Both preserve IDs and vocal-language records of retained recordings; changed signatures invalidate old evidence, actual deletion clears it. Full rebuild reparses every file without first deleting the library. Response means queued, not completed. Before enumeration the worker retries persisted tag transactions, never overwrites external conflicts, and defers affected folders while recovery is unresolved; see get_diagnostics.tagWriting and get_logs. Observe get_status and logs for scan progress/errors.", "\"full\":{\"type\":\"boolean\"}", []),
        Tool("get_diagnostics", "Read songFilter current annotation/tags/readiness/count and effective-MANUAL complement policy; version, process ID/executable path, runtime framework/architecture/dynamic code support, app/runtime/model/component directories, portable marker and dataDirectorySource (portable/environment/localAppData), data paths, library counts, engine state, typography default chain/installed Microsoft YaHei availability/actual shaped Chinese glyph families (normal and bold), lyricsPanel follow/manual/position/layout diagnostics (created=false before panel creation), artistList groups/current letter/visible range diagnostics, folderNavigation default expansion/local collapse preferences/temporary reveal counts (created=false before window creation), songVisibility/rememberedVisibility/queueVisibility one-shot reveal, containment, actual full-row visibility, initial visibility, centering/edge-clamp result, center error and skip reason diagnostics (created=false before creation/after close), mainLayout.smartTagColumns reports the four optional MOOD/VOICE/GENRE/CALMNESS column visibility, actual width and display order, missing-value/source/check policies, vector-pencil MANUAL indicators and realized cell visibility/help text, selectionAfterCorrection next-survivor policy/result/selectedTrackIds/visibility (no names), inline batch-panel interaction and last quick-correction state/dimension/target count without song names; mainLayout.songCopy reports Ctrl+C current-list title-copy selection count, state and lastCopiedCount without reading clipboard contents; mainLayout libraryHeaderVisible, libraryHeaderCompact (icon-only actions), libraryAddFolderVisible, actual navigation/song/artist/lyrics/splitter widths and visibility, responsive limits, one-shot folder-expansion fitting and navigationOverflow/songOverflow immediate click-through clipped navigation/all-song-column text reveal geometry/lifecycle/row height/32-DIP rightClearance/textViewportWidth/current column tag (null when hidden)/borderless horizontal reading state and actual-theme composited palette/contrast diagnostics (no names; created=false before creation/after close), queueSource committed/pending source, handoff revision/status and history-only anchor index, tagWriting native format policy/limits, journaled commit/candidate binding, pending recovery count/problem (retried before any normal rescan), and latest saved/rejected outcome/reason without lyric content, and latest playback error. Output audioFormat/sampleRate share get_output idle/pending/active semantics; idle actualDevice/actualRate are null, while windowsDeviceDefault/windowsMix describe device configuration. Read-only; never creates a window, navigates or starts audio. No arguments.", "", [], true),
        Tool("get_logs", "Read the tail of app or playback logs (default app, 50 lines, at most 200 lines / 64 KiB). App logs include tagwriter success/failure, file path, cover/lyrics operations and ID3v1 preservation, without lyrics content. Older versions logged only failures. No arbitrary file access.",
            "\"kind\":{\"type\":\"string\",\"enum\":[\"app\",\"playback\"]},\"lines\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":200}", [], true),
        Tool("get_appearance", "Read the local display mode, theme color and all available palettes with light/dark hex colors.", "", [], readOnly: true),
        Tool("set_appearance", "Apply and save local display mode and/or theme color immediately. Omitted fields are preserved. Returns get_appearance.",
            """ "mode":{"type":"string","enum":["system","light","dark"]},"color":{"type":"string","enum":["pine","ocean","iris","rose","amber","graphite"]} """, [], minProperties: 1),
        Tool("show_window", "Show and activate the main player window. Other MCP tools do not activate windows.", "", []),
        Tool("settings_window", "Open, inspect, scroll, capture (via Avalonia RenderTargetBitmap without stealing focus or mouse/keyboard), or close the Settings window. action=open opens (or switches section) with optional section (e.g. '同步'), optional scrollY, and optional activate (default false so it never disturbs the desktop). action=capture renders the open Settings window directly to a PNG file (optional path under temp or app data directory; auto-generated in temp when omitted), optionally switching section and scrollY first, and returns dimensions, path, sections and scroll bounds. action=status reports open state, selectedSection, all registered sections and scroll bounds; action=close closes the Settings window. Rejects unknown section names. Same service in development and production.", "\"action\":{\"type\":\"string\",\"enum\":[\"open\",\"status\",\"capture\",\"close\"]},\"section\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":64},\"activate\":{\"type\":\"boolean\"},\"scrollY\":{\"type\":\"number\",\"minimum\":0,\"maximum\":100000},\"path\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":1000}", ["action"]),
        Tool("capture_window", "Render the live MainWindow or SettingsWindow directly to a PNG file via Avalonia RenderTargetBitmap without touching mouse/keyboard, changing window focus, or requiring the window to be unobscured. target selects main (default) or settings. For target=settings, automatically opens the Settings window without activation if closed, supports optional section (e.g. '同步'), scrollY and closeAfter (default false). path is optional and must be a .png strictly inside the system temp directory or app data directory (auto-generated in temp when omitted). scale optionally overrides DPI scaling (0.5-3.0). Same service in development and production.", "\"target\":{\"type\":\"string\",\"enum\":[\"main\",\"settings\"]},\"section\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":64},\"scrollY\":{\"type\":\"number\",\"minimum\":0,\"maximum\":100000},\"scale\":{\"type\":\"number\",\"minimum\":0.5,\"maximum\":3.0},\"closeAfter\":{\"type\":\"boolean\"},\"path\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":1000}", [])
    );

    JsonObject Appearance() => new()
    {
        ["mode"] = app.Settings.Current.Theme.ToString().ToLowerInvariant(),
        ["color"] = app.Settings.Current.ThemeColor.ToString().ToLowerInvariant(),
        ["palettes"] = new JsonArray(Enum.GetValues<ThemeColor>().Select(ThemePalette.For).Select(p => (JsonNode)new JsonObject
        {
            ["color"] = p.Id.ToString().ToLowerInvariant(), ["label"] = p.Label,
            ["light"] = $"#{p.Light.R:X2}{p.Light.G:X2}{p.Light.B:X2}", ["dark"] = $"#{p.Dark.R:X2}{p.Dark.G:X2}{p.Dark.B:X2}"
        }).ToArray())
    };

    static JsonObject Tool(string name, string description, string properties, string[] required, bool readOnly = false, bool destructive = false, int minProperties = 0, bool openWorld = false)
    {
        if (name == "lan_sync_status") description += " peerScheduleProtocol=1 accepts optional authenticated schedule diagnostics peerId (the phone-local connection identity, not a credential), pairedComputerCount (1-32) and metadataPeer. Android stores each PC connection/mapping and retry independently; UI selection does not change an active transfer. These fields are peer reports and may be stale; aggregate transfer counters are not per-PC attribution. Existing tool parameters and scope authentication are unchanged.";
        if (name == "get_diagnostics") description += " dotnetRuntime reports kind (framework-dependent/self-contained/native-aot), actual CLR directory (null for NativeAOT) and version. runtimeDirectory remains the application/dependency folder. The daily managed package uses installed .NET 10 x64; required NuGet/native dependencies remain bundled.";
        if (name == "get_diagnostics") description += " externalFiles reports the shared file-association/open_files state, directory, trackCount, failedFiles, generation and play-before-directory-read policy; directories are nonrecursive and session-only. song_filter reads the displayed temporary list using the normal paging/filter service.";
        if (name == "get_diagnostics") description += " Startup restores queue/track/position in released-pause idle state without initializing libmpv; engineReady=false is expected until first playback. First play still validates the endpoint and output safety. lifecycle.startup includes mainEntered/platformStarting/themeReady/servicesReady/windowOpened/libraryReady/rowsReady cumulative ms, startupWork contains per-phase durations, compositeImagePresent reports the managed precompiled composite image on disk (not a claim that OS caches are cold). No persistent background player is installed.";
        if (name == "get_diagnostics") description += " lifecycle reports startup servicesReady/windowOpened/libraryReady milliseconds since process creation, shutdownState running/requested/cleaning and measured shutdown stage durations. shutdown.uiHidden measures exit request to window hiding after the menu callback returns; shutdown totals are recorded in get_logs after exit. No arguments.";
        if (name is "lan_sync_status" or "lan_sync_control") description += " Automatic startup is asynchronous: starting=true with enabled=false/port=0 means firewall verification is pending; the UI, MCP and local playback remain available. start waits asynchronously for the same verified listener; stop cancels pending startup. firewall.durationMs measures the last reconciliation. firewall.helper reports reuse, current processId (0 when closed), starts and requests of the fixed embedded rule manager. This private stdio helper is reused at the player's existing privilege, closes after verified exit cleanup or parent pipe EOF, and accepts no arbitrary commands; UAC repair remains a separate one-shot helper. No new inputs.";
        if (name is "lan_sync_status" or "get_diagnostics") description += " Latest clients negotiate fileComparisonPolicy=mtime_then_size_then_last_edit: for two present files, newer filesystem mtime wins; equal mtime and size means equal without content reads; only equal mtime with unequal size consults the one stored editedAtMs per file, newer wins (missing=0, equal/unavailable remains a conflict). Confirmed unchanged landing pairs retain filesystem timestamp-rounding correspondence. Deletion/unknown state still requires the existing baseline rules. Tag writes keep filesystem mtime and overwrite only their latest successful software edit time, bound to current size+mtime; no edit history. Transfers retain the source's edit time, never assign receipt time. fileSync.lastFileEditTime and tagWriting.lastFileEditTime report policy/history=false/unit/problem without paths. Existing input Schema is unchanged and old peers keep the previous comparison behavior.";
        if (name == "lan_sync_status") description += " fileSync.expiredUploadPolicy=fresh_admission_restart and restartedUploads diagnose retired uploads. Repeating file_begin for an expired/aborted upload with the same operation/source/preconditions rechecks baseline, permissions and all upload/space budgets, then restarts at offset zero (optional restarted=true). A live owned prefix continues normally. Prepared/committed/acknowledged transactions are never reset; substituted private parts are retained and refused. Retired file_chunk returns upload_restart_required rather than a misleading zero-offset acknowledgement. Older phone calls remain compatible; no new MCP parameters.";
        if (name == "lan_sync_status") description += " fileSync.metadataDelta reports protocol=1, policy=confirmed_snapshot_delta, history=false and process counters rounds/fullRounds/rowsSent. Latest phones retain the confirmed metadata checkpoint and receive only changed remote metadata and baseline rows, including deletion tombstones and the latest software edit time. No-change rounds return zero file metadata rows. Initial/lost/incomplete caches require a full reset; failed/cancelled/conflicted rounds never confirm a new cursor. Authenticated schedules add lastMetadataRows (sum of received file metadata paths) and lastIncremental (all completed mappings used a retained checkpoint); reading_delta is a progress stage. Last edit times are loaded in one local query, without edit history. Existing MCP input Schema and older peer behavior remain unchanged.";
        if (name == "lan_sync_status") description += " Latest phones persist their current local file inventory and outstanding change hints across foreground gaps and process restarts. Automatic checks use system MediaStore generations and app-owned file writes; unchanged checks do not start reconciliation or enumerate directories, and changed hints restat only affected paths. Late notifications from completed sync writes are compared against confirmed baselines before scheduling more work. External lyrics/cover/CUE edits require the phone's Refresh external files action, which performs one complete selected-folder inventory; initial or missing inventories also scan once. No 15-minute phone full-scan fallback or recursive phone directory watches. Per-file transfer/commit checks remain live. Schedule state=checking means a lightweight check (running=false); transferring means a file action. nextReconcile=0 means no scheduled full scan, watchDirectories=0 is expected under this policy. Authenticated schedules still report lastLocalIndexHits/lastLocalIndexMisses (completed mappings), lastLocalIndexRefreshedFiles (hint paths restatted), lastLibraryMetadataReusedFiles (paths supplied by daily descriptor observations). Values describe the last completed round and may be stale; use reportedAt. No new MCP parameters or Schema changes; production and development share the same implementation.";
        if (name == "lan_sync_status") description += " fileSync.audioReuse protocol=1 automatically reuses an existing exact media byte range for changed MP3/FLAC/single-data WAV/single-mdat M4A/MP4 files only. It hashes the changed file's media bytes with SHA256 to prove equality, transfers all other bytes and reconstructs the exact source through the existing staging/backup/conditional commit. New, small, unsupported, ambiguous or different-media files use complete transfer. Unchanged metadata scans never read audio. audioReuse.hashBytes/reusedBytes/copies are process counters for PC validation and PC-local upload copies; phone schedules optionally add lastAudioReusedBytes/lastAudioReusedFiles for both directions (last completed round, possibly stale). These hashes are separate from the original metadata-comparison hashBytes=0/hashPurpose=none. Old peers keep complete transfer; existing MCP parameters/Schema are unchanged. Interrupted unacknowledged local copies retire only identity-owned private staging; prepared/committed receipts are never reset.";
        if (name == "lan_sync_status") description += " manifestCache reports bounded PC metadata snapshots: hits/misses/invalidated/entries/estimatedBytes, incrementalHits (successful refresh/rebinding of a retained snapshot), refreshedPaths (event/library-observed paths applied), libraryMetadataReused (paths supplied by the daily scanner without a second size/mtime read), fullScans, sharedEstimatedBytes, maximumEntries=16, maximumBytes=67108864, maximumSharedBytes=67108864 and fallbackMs=900000. source=library_scan_and_path_watcher. Healthy continuous watches allow ordinary audio/sidecar leaf updates to refresh only those paths; the library scanner shares exact enumeration metadata, and its 2-second debounce does not discard inventories again. Directory/link/case-only rename, unknown layout, CUE/related dependency directories, failed watches, root/authorization changes and 15-minute expiry require full enumeration. Incremental refreshes retain the original full-scan expiry; no audio hashing or edit history. Cached/incremental plans do not consume the twenty fresh-scans-per-minute budget. TLS plan adds optional incremental/refreshedPaths/libraryMetadataReused alongside cacheHit/scanMs (refresh elapsed time is measured). Per-file transfer/commit checks stay live, and incomplete refreshes cannot infer deletion. Authenticated schedules retain lastPreparationMs/lastFirstTransferMs/lastProtocolRequests/lastManifestCacheHit from completed mappings, possibly stale; state=library_refresh indexes durable affected paths. No new MCP parameters or Schema changes; development and production share the implementation.";
        if (name == "lan_sync_status") description += " stSync reports JeekTools.Sync integration (protocol=1): Syncthing-compatible .stfolder marker verification (missing marker after initialization trips folder_marker_missing instead of propagating mass deletions), .stignore path filtering, persistent fileWatch revision across restarts, on-demand head+tail fingerprint rename (preserving FileEditTimes for embedded lyrics/covers), and zero-idle-traffic UDP LAN auto-discovery (service=jeekmusic, port 47821). Personal-server admission uses generous authenticated ceilings (64 connections, 16 unauthenticated / 8 per source, 32 authenticated / 16 per source, 12 sessions per device with idleEvictions), 15s TLS/auth handshake deadlines for cellular/FRP latency, failure-based per-source throttling (30 auth/pre-auth failures per minute; 600/min raw flood valve), queued work/large-frame admission (4 permits, up to 5s wait), and smooth 128 MB/s per-device transfer pacing without artificial write cooldowns. recentEvents retains up to 20 sanitized rejection/error/eviction/recovery events mirrored to throttled [lan] app.log entries, and successful authenticated connections also emit throttled (60s per device/source) sanitized [lan] connected logs. Clean client EOF and idle timeouts between requests do not increment protocolFailures.";
        var tool = new JsonObject
        {
            ["name"] = name, ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = JsonNode.Parse("{" + properties + "}"),
                ["required"] = new JsonArray(required.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()), ["additionalProperties"] = false
            },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["destructiveHint"] = destructive, ["openWorldHint"] = openWorld }
        };
        if(name is "preference_profile" or "preference_data") tool["inputSchema"]!["properties"]!["ownerConfirmed"]=new JsonObject { ["type"]="boolean",["description"]="import_regression only: explicit learning data owner and current recording-version confirmation; exactly eleven local legacy answers, regression only, never training" };
        if(name=="preference_profile") tool["inputSchema"]!["properties"]!["purpose"]=new JsonObject { ["type"]="string",["enum"]=new JsonArray("personal"),["description"]="Deprecated. Only personal is accepted; synthetic fixtures must configure an isolated database directly" };
        if(name is "preference_data" or "preference_profile" or "preference_batch" or "preference_answer" or "preference_training" or "preference_conflicts")
        {
            tool["inputSchema"]!["properties"]!["dimension"]=new JsonObject { ["type"]="string",["enum"]=new JsonArray("MOOD","VOICE","GENRE","CALMNESS"),["description"]="Independent head; defaults to active UI dimension. No missing labels are inferred. Shared audio cache and leakage-safe recording split." };
            tool["description"]=description+" Four independent dimensions: MOOD SPORT/NON_SPORT, VOICE VOCAL/INSTRUMENTAL, GENRE CLASSICAL/NON_CLASSICAL, CALMNESS CALM/NON_CALM. Single-dimension withdrawal/conflict invalidates that head only; identity pollution invalidates affected evaluation across heads. Manual overrides final; ClassicalTitles overrides personal GENRE in automatic output; legacy QUIET is NON_SPORT only.";
        }
        if (name == "lan_sync_control")
        {
            var propertiesNode = tool["inputSchema"]!["properties"]!;
            propertiesNode["action"]!["enum"]!.AsArray().Add((JsonNode?)JsonValue.Create("external_address"));
            propertiesNode["action"]!["enum"]!.AsArray().Add((JsonNode?)JsonValue.Create("probe_lan_discovery"));
            propertiesNode["externalAddress"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300, ["description"] = "external_address action only: persist phone-facing hostname:port, tls://host:port or https://host:port. Empty clears. TLS TCP passthrough only; no HTTP paths. Does not configure NAT or prove reachability. invite without host uses this saved endpoint; explicit host preserves legacy override." };
            tool["description"] = tool["description"]!.GetValue<string>() + " external_address persists externalAddress for QR invitations and invalidates outstanding invitations. probe_lan_discovery sends a loopback UDP probe to verify this PC's LanDiscoveryBeacon responds with its LAN hosts and port. invite may omit host to use the saved external endpoint, including its advertised port. Cannot combine saved endpoint with advertisedPort. This remains TLS TCP, including when entered with https://; no HTTP proxy support. Status exposes externalAddress, externalTransport and externalReachability=not_verified.";
            propertiesNode["jobId"] = new JsonObject { ["type"] = "string", ["minLength"] = 32, ["maxLength"] = 32 };
            propertiesNode["bindAddress"] = new JsonObject { ["type"] = "string", ["maxLength"] = 15 };
            propertiesNode["advertisedPort"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 65535 };
            propertiesNode["credentialDays"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 365, ["description"]="Deprecated compatibility input; ignored. Paired credentials persist until revoked or re-paired." };
            propertiesNode["permissions"] = JsonNode.Parse("{\"type\":\"object\",\"description\":\"Retired compatibility parameter: always rejected; omit it. Pairing grants all capabilities; use revoke to remove access.\",\"additionalProperties\":false,\"required\":[\"readMusic\",\"writeSync\",\"manageLearning\",\"downloadLearning\"],\"properties\":{\"writeFiles\":{\"type\":\"boolean\",\"description\":\"Retired; paired devices can create/update within registered roots.\"},\"deleteFiles\":{\"type\":\"boolean\",\"description\":\"Retired; paired devices can delete with confirmed baselines and backups.\"},\"readMusic\":{\"type\":\"boolean\"},\"writeSync\":{\"type\":\"boolean\"},\"manageLearning\":{\"type\":\"boolean\"},\"downloadLearning\":{\"type\":\"boolean\"}}}");
        }
        if(name=="preference_training") tool["inputSchema"]!["properties"]!["downloadConfirmed"]=new JsonObject { ["type"]="boolean",["description"]="learn/resume only: confirms initial 615 MB public model plus several GB private CPU dependencies; at least 6 GB disk, no song/label upload. Omitted means pause before first download." };
        if(name is "search_tracks" or "song_filter")
        {
            tool["inputSchema"]!["properties"]!["annotation"]=new JsonObject { ["type"]="string",["enum"]=new JsonArray("all","manual","unannotated"),["description"]="Mutually exclusive current effective four-dimension manual annotation state. Unannotated includes missing/AUTO/PERSONAL results; ignores audit and learning answers. Before paging. Search defaults all without saving; song_filter persists UI preference." };
            if(name=="song_filter") tool["inputSchema"]!["properties"]!["tags"]=JsonNode.Parse(FilterTags);
            else {
                tool["inputSchema"]!["properties"]!["onlyManual"]=new JsonObject { ["type"]="boolean",["description"]="Compatible alias: true means annotation=manual; false/omitted adds no constraint. true with annotation=all/unannotated is rejected. Does not persist UI filter." };
                tool["description"]=description+" annotation selects all/manual/unannotated on the full result before paging; onlyManual=true remains compatible with manual. Missing results are unannotated. Sealed learning answers and audit history never count.";
            }
        }
        if (minProperties > 0) tool["inputSchema"]!["minProperties"] = minProperties;
        return tool;
    }

    string? _lastPlayerError;

    internal async Task<JsonObject> CallAsync(string name, JsonObject a)
    {
        if (name == "edit_file_tags")
        {
            var track = Track(Required(a, "trackId").GetValue<long>());
            var tagChanges = FileTag.All.Where(f => a.ContainsKey(f.Key)).ToDictionary(f => f, f => a[f.Key]?.ToString() ?? "");
            return TrackJson(await FileTag.SaveAsync(app, track, tagChanges));
        }
        if (name == "folder_cover")
        {
            var action = Required(a, "action").GetValue<string>();
            var folderId = Required(a, "folderId").GetValue<long>();
            var dir = (a["dir"]?.GetValue<string>() ?? "").Replace('/', '\\');
            var trackId = a["trackId"]?.GetValue<long>();
            var imagePath = a["imagePath"]?.GetValue<string>();
            if (action is not ("status" or "reset" or "set") ||
                (action == "set" ? (trackId is null) == (imagePath is null) : trackId is not null || imagePath is not null))
                throw new ArgumentException("Only set requires exactly one of trackId and imagePath");
            var node = app.Library.Snapshot.Node(folderId, dir) ?? throw new ArgumentException("Unknown library directory");
            if (action != "status") await app.CoverArt.SetFolderCoverAsync(node, trackId, imagePath);
            var art = await app.CoverArt.FolderCoverAsync(node);
            return new JsonObject
            {
                ["folderCoverProtocol"] = 1, ["waitingForTrack"] = art.Mode == "track" && art.Selected is null,
                ["folderId"] = folderId, ["dir"] = node.Dir, ["mode"] = art.Mode, ["automatic"] = art.Mode == "auto",
                ["selectedTrackId"] = art.Selected?.Id, ["effectiveTrackId"] = art.Effective?.Id, ["hasCover"] = art.Bitmap is not null,
            };
        }
        if (name == "artist_cover")
        {
            var action = Required(a, "action").GetValue<string>();
            if (action is not ("status" or "reset" or "set") || (action == "set") != a.ContainsKey("trackId"))
                throw new ArgumentException("Only set requires trackId");
            var covers = app.CoverArt;
            long? trackId = action == "set" ? Required(a, "trackId").GetValue<long>() : null;
            var key = a["artistKey"]?.GetValue<string>();
            if (key is null && trackId is { } id)
            {
                var artists = covers.ArtistsForTrack(Track(id));
                if (artists.Count != 1) throw new ArgumentException("Specify one artistKey from the track's artistKeys");
                key = artists[0].NameKey;
            }
            if (key is null || !app.Library.Snapshot.ArtistByKey.TryGetValue(key, out var artist))
                throw new ArgumentException("Unknown artistKey");
            if (action != "status")
                await covers.SetArtistCoverAsync(key, trackId);
            var choice = covers.ArtistChoice(artist);
            var selected = artist.Tracks.FirstOrDefault(t => t.TrackKey == choice);
            var effective = await covers.ArtistCoverAsync(artist);
            return new JsonObject
            {
                ["artistKey"] = key, ["automatic"] = choice is null,
                ["artistCoverProtocol"] = 1, ["waitingForTrack"] = choice is not null && selected is null,
                ["selectedTrackId"] = selected?.Id,
                ["effectiveTrackId"] = effective.Track?.Id,
            };
        }
        if(name=="sync_backups")
        {
            McpSession.Validate(a,Catalog.OfType<JsonObject>().Single(t=>t["name"]!.GetValue<string>()==name)["inputSchema"]!.AsObject());
            var action=a["action"]!.GetValue<string>();
            if(action=="list"?a.ContainsKey("receipt"):!a.ContainsKey("receipt") || a.ContainsKey("offset"))throw new ArgumentException("Invalid backup action fields");
            return await app.WindowsReplicas.Backups(a["mappingId"]!.GetValue<string>(),action,a["receipt"]?.GetValue<string>(),a["offset"]?.GetValue<int>()??0);
        }
        if(name is "sync_collections" or "sync_control" or "sync_status" or "sync_conflicts")
        {
            McpSession.Validate(a,Catalog.OfType<JsonObject>().Single(t=>t["name"]!.GetValue<string>()==name)["inputSchema"]!.AsObject());
            var action=a["action"]?.GetValue<string>()??"list";
            var fields=(name,action) switch {
                ("sync_status",_)=>new[] { "mappingId" },
                ("sync_collections","list")=>Array.Empty<string>(),
                ("sync_collections","roots")=>["peerId"],
                ("sync_collections","bind")=>["peerId","rootId","collectionId","folderId"],
                ("sync_collections","bind_folder")=>["name","path"],
                ("sync_collections","clear_folder")=>["collectionId"],
                ("sync_collections","set_folder_sync")=>["folderId","enabled"],
                ("sync_collections","unbind")=>["mappingId"],
                ("sync_control",_)=>["mappingId"],
                ("sync_conflicts","choose")=>["mappingId","id","replicaId","version"],
                ("sync_conflicts","choose_all")=>["mappingId","side"],
                ("sync_conflicts","list")=>["mappingId","offset"],_=>throw new ArgumentException("Invalid action") };
            if(name=="sync_collections" && action=="bind")
            {
                if(a.Any(p=>p.Key!="action" && !fields.Contains(p.Key)) || !a.ContainsKey("peerId") || !a.ContainsKey("folderId") || (!a.ContainsKey("rootId") && !a.ContainsKey("collectionId")))
                    throw new ArgumentException("Invalid action arguments");
            }
            else if(a.Any(p=>p.Key!="action" && !fields.Contains(p.Key)) || fields.Where(f=>f!="offset" && !(name=="sync_status" && f=="mappingId")).Any(f=>!a.ContainsKey(f)))
                throw new ArgumentException("Invalid action arguments");
            var mapping=a["mappingId"]?.GetValue<string>();
            if(name=="sync_status")return app.WindowsReplicas.Status(mapping);
            if(name=="sync_conflicts")return action=="choose_all"?app.WindowsReplicas.ChooseAllConflicts(mapping!,Required(a,"side").GetValue<string>()):app.WindowsReplicas.Conflicts(mapping!,a["id"]?.GetValue<string>(),a["replicaId"]?.GetValue<string>(),a["version"]?.GetValue<string>(),a["offset"]?.GetValue<int>()??0);
            if(name=="sync_control")return action=="sync"?await app.WindowsReplicas.Synchronize(mapping!):app.WindowsReplicas.Control(mapping!,action);
            if(action=="roots")return new JsonObject { ["peerId"]=a["peerId"]!.GetValue<string>(), ["roots"]=await app.GroupSync.FetchPeerRoots(a["peerId"]!.GetValue<string>()) };
            if(action=="bind")
            {
                var peerId=a["peerId"]!.GetValue<string>();
                var targetId=a["rootId"]?.GetValue<string>()??a["collectionId"]!.GetValue<string>();
                var folderId=a["folderId"]!.GetValue<long>();
                return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>app.WindowsReplicas.Bind(peerId,targetId,folderId));
            }
            if(action=="bind_folder")
            {
                return await app.GroupSync.BindMeshFolderAsync(a["name"]!.GetValue<string>(), a["path"]!.GetValue<string>());
            }
            if(action=="clear_folder")
            {
                app.GroupSync.ClearMeshFolderLocalPath(a["collectionId"]!.GetValue<string>());
                return app.GroupSync.Collections();
            }
            if(action=="set_folder_sync")
            {
                return await Task.Run(()=>app.GroupSync.SetFolderSyncEnabled(a["folderId"]!.GetValue<long>(), a["enabled"]!.GetValue<bool>()));
            }
            return await Task.Run(()=>action switch {
                "unbind"=>app.WindowsReplicas.Control(mapping!,"unbind"),
                _=>app.GroupSync.Collections() });
        }
        if(name is "sync_peers" or "sync_mesh")
        {
            McpSession.Validate(a,Catalog.OfType<JsonObject>().Single(t=>t["name"]!.GetValue<string>()==name)["inputSchema"]!.AsObject());
            var action=Required(a,"action").GetValue<string>();
            if(name=="sync_peers")
            {
                var allowed=action switch {
                    "list"=>Array.Empty<string>(),
                    "pair"=>new[] { "invitation" },
                    "set_sync"=>new[] { "peerId","enabled" },
                    "sync"=>new[] { "peerId" },
                    "forget"=>new[] { "peerId" },
                    "revoke"=>new[] { "deviceId" },
                    _=>throw new ArgumentException("Invalid action") };
                if(a.Any(p=>p.Key!="action" && !allowed.Contains(p.Key)))throw new ArgumentException("Invalid action arguments");
                if(action!="sync" && allowed.Any(f=>!a.ContainsKey(f)))throw new ArgumentException("Missing required arguments");
                if(action=="pair")return await app.GroupSync.Pair(a["invitation"]!.GetValue<string>());
                if(action=="set_sync")
                {
                    var pid=a["peerId"]!.GetValue<string>();
                    var en=a["enabled"]!.GetValue<bool>();
                    if(!en)app.WindowsReplicas.CancelForPeer(pid);
                    return app.GroupSync.SetPeerSyncEnabled(pid,en);
                }
                if(action=="sync")return await app.GroupSync.Synchronize(a["peerId"]?.GetValue<string>());
                if(action=="forget") { var pid=a["peerId"]!.GetValue<string>();app.WindowsReplicas.CancelForPeer(pid);app.GroupSync.Forget(pid); }
                if(action=="revoke") { app.GroupSync.RevokeDevice(a["deviceId"]!.GetValue<string>()); }
                return new JsonObject { ["peers"]=app.GroupSync.Peers(), ["devices"]=app.GroupSync.MeshDevices() };
            }
            var meshAllowed=action=="sync"?new[] { "peerId" }:Array.Empty<string>();
            if(a.Any(p=>p.Key!="action" && !meshAllowed.Contains(p.Key)))throw new ArgumentException("Invalid action arguments");
            if(action=="sync")return await app.GroupSync.Synchronize(a["peerId"]?.GetValue<string>());
            return await Task.Run(()=>app.GroupSync.Status());
        }
        if (name == "lan_sync_control" && a["externalAddress"] is not null && a["action"]?.GetValue<string>() != "external_address")
            throw new ArgumentException("externalAddress is only supported for external_address");
        if (name == "lan_sync_control" && a["action"]?.GetValue<string>() == "start")
        {
            await app.LanSync.StartAsync(a["port"]?.GetValue<int>());
            return app.LanSync.Diagnostics();
        }
        if(name=="lan_file_conflicts") {
            if(Required(a,"action").GetValue<string>()=="open") { await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=> { if(app.ShowSyncConflicts is null)throw new InvalidOperationException("Main window not ready");app.ShowSyncConflicts(); });return new JsonObject { ["opened"]=true }; }
            return await app.LanSync.FileConflicts(Required(a,"action").GetValue<string>(),a["id"]?.GetValue<string>(),a["choice"]?.GetValue<string>(),a["offset"]?.GetValue<int>()??0);
        }
        if (name == "lan_sync_control" && a["port"] is not null && a["action"]?.GetValue<string>() is not ("start" or "configure"))
            throw new ArgumentException("port is only supported for start/configure");
        if(name=="lan_sync_control" && a["permissions"] is JsonObject retired) LanPairingPolicy.RejectLegacyPermissions(retired);
        if(name=="lan_sync_control" && a["action"]?.GetValue<string>()=="firewall_repair") return await app.LanSync.RepairFirewall();
        if(name=="lan_sync_control" && a["action"]?.GetValue<string>()=="probe_lan_discovery") return await app.LanSync.ProbeLanDiscoveryAsync();
        if(name=="lan_file_backups")return await Task.Run(()=>app.LanSync.FileBackups(Required(a,"action").GetValue<string>(),a["receipt"]?.GetValue<string>(),a["offset"]?.GetValue<int>()??0));
        if(name=="preference_data" && a["action"]?.GetValue<string>()=="capture") return await app.Preferences.CaptureDailyFeedback();
        if ((name is "preference_data" or "preference_profile") && a["action"]?.GetValue<string>()=="import_regression") return await app.Preferences.ImportWorkoutRegression(Required(a,"path").GetValue<string>(),a["ownerConfirmed"]?.GetValue<bool>()==true);
        if(name=="preference_batch" && a["action"]?.GetValue<string>()=="match") { if(a["dimension"] is { } dim) app.Preferences.SelectDimension(dim.GetValue<string>()); return await app.Preferences.MatchLocalBatch(); }
        if (name == "preference_inventory" && a["action"]?.GetValue<string>() == "register") return await app.Preferences.PrepareBatch(inventoryOnly:true);
        if (name == "preference_batch" && a["action"]?.GetValue<string>() == "prepare") { if(a["dimension"] is { } dim) app.Preferences.SelectDimension(dim.GetValue<string>()); await app.Preferences.PrepareBatch(); return app.Preferences.Batch(false); }
        if (name == "lan_sync_control" && a["action"]?.GetValue<string>() == "invite" && a["includeQr"]?.GetValue<bool>() == true)
        {
            McpSession.Validate(a, Catalog.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == name)["inputSchema"]!.AsObject());
            var saved = a["host"] is null ? LanPairingQr.ParseExternalAddress(app.LanSync.ExternalAddress) : ((string Host, int Port)?)null;
            if (saved is not null && a["advertisedPort"] is not null) throw new ArgumentException("advertisedPort requires explicit host");
            var host = saved?.Host ?? Required(a, "host").GetValue<string>();
            await LanPairingQr.ValidatePhoneHost(host);
            var invitation = app.LanSync.Invite(host, saved?.Port ?? a["advertisedPort"]?.GetValue<int>(), a["permissions"] as JsonObject, a["credentialDays"]?.GetValue<int>() ?? 90);
            return new JsonObject { ["invitation"] = invitation, ["qrPngBase64"] = Convert.ToBase64String(LanPairingQr.Encode(invitation)) };
        }
        if (name == "check_update")
        {
            McpSession.Validate(a, Catalog.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == name)["inputSchema"]!.AsObject());
            var companionTask = Task.Run(async () =>
            {
                try { return (Result: (JeekTools.Update.CompanionSyncResult?)await app.Updates.SyncCompanionApkAsync(), Error: (string?)null); }
                catch (Exception ex) { return (Result: (JeekTools.Update.CompanionSyncResult?)null, Error: ex.Message); }
            });
            Update.UpdateInfo? info = null;
            string? desktopError = null;
            try { info = await app.Updates.CheckAsync(manual: true); }
            catch (Exception ex) { desktopError = ex.Message; }
            var (companionSync, companionError) = await companionTask;
            var localApk = companionSync?.Release ?? app.Updates.CompanionApk.Current();
            JsonArray? sourcesArray = null;
            if (info is not null)
            {
                sourcesArray = new JsonArray();
                foreach (var src in info.Sources)
                {
                    sourcesArray.Add((JsonNode)new JsonObject
                    {
                        ["name"] = src.Name,
                        ["manifestUrl"] = src.ManifestUrl,
                        ["packageUrl"] = src.PackageUrl,
                    });
                }
            }
            var autoState = app.UpdateCoordinator?.Snapshot;
            return new JsonObject
            {
                ["currentVersion"] = Update.UpdateService.CurrentVersionName,
                ["currentVersionNumber"] = Update.UpdateService.CurrentVersion,
                ["buildTime"] = Update.UpdateService.BuildTimeText,
                ["releasesPage"] = Update.UpdateService.ReleasesPage,
                ["mirrorReleasesPage"] = Update.UpdateService.MirrorReleasesPage,
                ["preferredSource"] = app.Updates.PreferredSourceName,
                ["autoUpdateCheck"] = app.Settings.Current.AutoUpdateCheck,
                ["autoDownloadUpdates"] = app.Settings.Current.AutoDownloadUpdates,
                ["autoUpdateState"] = autoState is null ? null : new JsonObject
                {
                    ["phase"] = autoState.Phase.ToString(),
                    ["readyVersion"] = autoState.ReadyVersion,
                    ["readyVersionName"] = autoState.ReadyVersionName,
                    ["waitingForPlayback"] = autoState.WaitingForPlayback,
                    ["waitingForSync"] = autoState.WaitingForSync,
                    ["error"] = autoState.ErrorMessage,
                },
                ["available"] = info is not null,
                ["desktopError"] = desktopError,
                ["update"] = info is null ? null : new JsonObject
                {
                    ["version"] = info.VersionName,
                    ["versionNumber"] = info.Version,
                    ["tag"] = info.Tag,
                    ["manifestSource"] = info.ManifestSource,
                    ["downloadUrl"] = info.DownloadUrl,
                    ["sources"] = sourcesArray,
                    ["size"] = info.Size,
                    ["sha256"] = info.Sha256,
                    ["notes"] = info.Notes,
                },
                ["companionPackage"] = new JsonObject
                {
                    ["available"] = localApk is not null,
                    ["downloaded"] = companionSync?.Downloaded ?? false,
                    ["sourceName"] = companionSync?.SourceName,
                    ["version"] = localApk?.VersionName,
                    ["versionCode"] = localApk?.VersionCode,
                    ["size"] = localApk?.Size,
                    ["sha256"] = localApk?.Sha256,
                    ["error"] = companionError,
                },
            };
        }
        if (name == "get_mobile_download")
        {
            McpSession.Validate(a, Catalog.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == name)["inputSchema"]!.AsObject());
            var explicitSync = a["sync"]?.GetValue<bool>();
            var probe = a["probe"]?.GetValue<bool>();
            var shouldSync = explicitSync ?? (probe ?? (app.Updates.CompanionApk.Current() is null));
            JeekTools.Update.CompanionSyncResult? synced = null;
            string? syncError = null;
            if (shouldSync)
            {
                try { synced = await app.Updates.SyncCompanionApkAsync(); }
                catch (Exception ex) { syncError = ex.Message; }
            }

            var current = synced?.Release ?? app.Updates.CompanionApk.Current();
            var links = app.LanSync.CreateDownloadLinks();
            var lanUrlsArray = new JsonArray();
            foreach (var u in links.LanUrls) lanUrlsArray.Add((JsonNode?)JsonValue.Create(u));

            var downloadUrl = links.PreferredUrl;
            string? qrBase64 = downloadUrl is { Length: > 0 }
                ? Convert.ToBase64String(JeekTools.Update.CompanionDownloadResolver.EncodeQrPng(downloadUrl))
                : null;

            return new JsonObject
            {
                ["mode"] = "pc_server",
                ["serverEnabled"] = app.LanSync.Port != 0,
                ["port"] = app.LanSync.Port,
                ["bindAddress"] = app.LanSync.BindAddress,
                ["isLoopbackOnly"] = links.IsLoopbackOnly,
                ["recommendedSource"] = "PC",
                ["downloadUrl"] = downloadUrl,
                ["lanUrls"] = lanUrlsArray,
                ["externalUrl"] = links.ExternalUrl,
                ["externalExpiresAt"] = links.ExternalExpiresAt?.ToString("O"),
                ["version"] = current?.VersionName,
                ["versionNumber"] = current?.VersionCode,
                ["size"] = current?.Size,
                ["sha256"] = current?.Sha256,
                ["localPackage"] = new JsonObject
                {
                    ["available"] = current is not null,
                    ["downloaded"] = synced?.Downloaded ?? false,
                    ["sourceName"] = synced?.SourceName,
                    ["syncing"] = app.Updates.CompanionApk.IsSyncing,
                    ["versionCode"] = current?.VersionCode,
                    ["versionName"] = current?.VersionName,
                    ["size"] = current?.Size,
                    ["sha256"] = current?.Sha256,
                    ["error"] = syncError ?? app.Updates.CompanionApk.LastError,
                },
                ["qrPngBase64"] = qrBase64,
            };
        }
        if (name != "set_smart_tags") return Call(name, a);
        McpSession.Validate(a, Catalog.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == name)["inputSchema"]!.AsObject());
        var changes = new Dictionary<TagDimension, Tag?>();
        foreach (var (key, dimension) in new[] { ("mood", TagDimension.MOOD), ("voice", TagDimension.VOICE), ("genre", TagDimension.GENRE), ("calmness", TagDimension.CALMNESS) })
            if (a[key] is { } node)
            {
                var value = node.GetValue<string>();
                changes[dimension] = value == "AUTO" ? null : Tags.Of(dimension, value) ??
                    throw new ArgumentException("Invalid tag for " + key);
            }
        var tracks = Required(a, "trackIds").AsArray().Select(n => Track(n!.GetValue<long>())).DistinctBy(t => t.TrackKey).ToArray();
        if (app.CorrectSmartTags is { } correct) await correct(tracks, changes, a["reason"]?.GetValue<string>());
        else await app.SmartTags.Override(tracks, changes, a["reason"]?.GetValue<string>());
        var committed = app.SmartTags.Read();
        return new JsonObject { ["count"] = tracks.Length,
            ["items"] = new JsonArray(tracks.Select(t => (JsonNode?)WithTags(TrackJson(t), committed.GetValueOrDefault(t.TrackKey))).ToArray()) };
    }

    JsonObject AnalyzeTracks(JsonObject a)
    {
        string action = Required(a, "action").GetValue<string>();
        if (action != "start")
        {
            if (a.Count != 1 || action is not ("status" or "cancel")) throw new ArgumentException("status/cancel accept only action");
            if (action == "cancel") analysisBatch.Cancel();
            return analysisBatch.Read();
        }
        var ids = Required(a, "trackIds").AsArray().Select(n => n!.GetValue<long>()).ToArray();
        if (ids.Length is < 1 or > 20 || ids.Distinct().Count() != ids.Length) throw new ArgumentException("Requires 1-20 distinct trackIds");
        var captured = ids.ToDictionary(id => id, id => {
            var track = Track(id);
            var path = app.Library.PathOf(track) ?? throw new ArgumentException("Recording offline");
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != track.Size || file.LastWriteTimeUtc.Ticks != track.Mtime)
                throw new InvalidOperationException("Recording stale; rescan before analysis");
            return (track, path);
        });
        bool force = a["force"]?.GetValue<bool>() ?? false;
        AudioTagger? sharedModel = null;
        analysisBatch.Start(ids, a["budgetSeconds"]?.GetValue<int>() ?? 60, async (id, token) => {
            var (track, path) = captured[id];
            var row = app.Db.Features(track.TrackKey);
            var retained = row is { Failed: false } && row.Signature == AnalysisFeature.Signature(track) ? FeaturesData.Parse(row.Data) : null;
            bool skip = !force && row?.AnalyzerVersion == AnalysisVersions.AnalyzerVersion && retained?.CurrentComplete == true;
            if (!skip)
            {
                var data = await TrackAnalyzer.Analyze(path, track, token, (pcm, ct) => (sharedModel ??= new AudioTagger()).AnalyzeWindows(pcm, ct));
                if (!data.CurrentComplete) throw new InvalidDataException("Incomplete model evidence; previous result retained");
                app.SmartTags.CommitAnalysis(track, data, token);
            }
            var explanation = app.SmartTags.Explain(track);
            var evidence = AnalysisEvidence.Parse(FeaturesData.Parse(app.Db.Features(track.TrackKey)?.Data)?.AnalysisEvidence);
            return new JsonObject { ["trackId"] = id, ["state"] = skip ? "already_current" : "committed",
                ["analyzerVersion"] = AnalysisVersions.AnalyzerVersion, ["baseEvidenceReused"] = evidence?.BaseEvidenceReused,
                ["workoutAvailable"] = explanation["automatic"]?["MOOD"] is not null,
                ["automatic"] = explanation["automatic"]?.DeepClone(), ["final"] = explanation["final"]?.DeepClone() };
        }, onFinished: () => { sharedModel?.Dispose(); sharedModel = null; });
        return analysisBatch.Read();
    }

    internal JsonObject Call(string name, JsonObject a)
    {
        var p = app.Player;
        switch (name)
        {
            case "singing_language": return SingingLanguages(a);
            case "open_files":
                var paths = Required(a, "paths").AsArray().Select(n => n!.GetValue<string>()).ToArray();
                if (paths.Any(path => !Path.IsPathFullyQualified(path) || !File.Exists(path) || !Scanner.AudioExtensions.Contains(Path.GetExtension(path))))
                    throw new ArgumentException("paths must contain existing absolute supported audio files");
                var opener = app.ExternalFiles ?? throw new InvalidOperationException("File opening service is not ready");
                _ = opener.OpenAsync(paths);
                return Queued();
            case "preference_inventory": return Required(a,"action").GetValue<string>() switch { "status"=>app.Preferences.Inventory(), "freeze"=>app.Preferences.FreezeStudy(), _=>throw new ArgumentException("Use asynchronous register") };
            case "preference_data":
            case "preference_profile":
                switch (Required(a,"action").GetValue<string>())
                {
                    case "status":
                    case "list": break;
                    case "create": app.Preferences.CreateProfile(Required(a,"name").GetValue<string>(),a["purpose"]?.GetValue<string>()??"personal"); break;
                    case "select": app.Preferences.SelectProfile(Required(a,"profileId").GetValue<string>()); break;
                    case "dimension": app.Preferences.SelectDimension(Required(a,"dimension").GetValue<string>()); break;
                    case "clear":
                    case "delete": app.Preferences.DeleteProfile(); break;
                    case "export": app.Preferences.Store.Export(app.Preferences.ActiveProfile,Required(a,"path").GetValue<string>()); break;
                    default: throw new ArgumentException("Unknown learning data action");
                }
                return app.Preferences.Status();
            case "preference_batch": if(Required(a,"action").GetValue<string>()!="status") throw new ArgumentException("Use asynchronous prepare"); return app.Preferences.Batch(false,a["dimension"]?.GetValue<string>());
            case "preference_answer": return app.Preferences.Answer(Required(a,"recordingId").GetValue<string>(),Required(a,"answer").GetValue<string>(),Required(a,"basis").GetValue<string>(),a["reason"]?.GetValue<string>()??"",a["resolve"]?.GetValue<bool>()??false,a["dimension"]?.GetValue<string>());
            case "preference_identity": app.Preferences.ReviewIdentity(Required(a,"recordingId").GetValue<string>(),Required(a,"work").GetValue<string>(),Required(a,"album").GetValue<string>(),Required(a,"artists").AsArray().Select(n=>n!.GetValue<string>()).ToArray(),Required(a,"exposed").GetValue<bool>()); return app.Preferences.Status();
            case "preference_training":
                var trainingAction=Required(a,"action").GetValue<string>();
                if(trainingAction is "learn" or "resume") return app.Preferences.Training.StartLearning(a["downloadConfirmed"]?.GetValue<bool>()==true);
                if(trainingAction=="diagnostics") return app.Preferences.Training.DeploymentStatus();
                if(trainingAction=="activate") { app.Preferences.Training.Activate(a["dimension"]?.GetValue<string>()??app.Preferences.ActiveDimension); return app.Preferences.Training.StartLearning(); }
                if(trainingAction=="cancel") app.Preferences.Training.Cancel(a["dimension"]?.GetValue<string>());
                else if(trainingAction!="status") return app.Preferences.Training.Start(trainingAction,a["dimension"]?.GetValue<string>());
                return app.Preferences.Training.Status(a["dimension"]?.GetValue<string>());
            case "preference_conflicts": return app.Preferences.Conflicts(a["dimension"]?.GetValue<string>());
            case "analyze_tracks": return AnalyzeTracks(a);
            case "fetch_resources": return FetchResources(a);
            case "song_filter": return SongFilter(a);
            case "checkpoint_client": app.CheckpointWindow?.Invoke(); app.SongColumnsControl?.Invoke(new JsonObject { ["action"]="save" }); app.QueuePersistence.SaveQueue(); app.Settings.WriteNow(); return new JsonObject { ["saved"]=true,["status"]=Status() };
            case "get_appearance": return Appearance();
            case "set_appearance":
                app.Settings.SetAppearance(
                    a["mode"] is { } modeNode ? Enum.Parse<ThemeMode>(modeNode.GetValue<string>(), true) : null,
                    a["color"] is { } colorNode ? Enum.Parse<ThemeColor>(colorNode.GetValue<string>(), true) : null);
                SettingsWindow.RefreshAppearance();
                return Appearance();
            case "get_status": return Status();
            case "lan_sync_status": return app.LanSync.Diagnostics();
            case "lan_sync_control":
                if (a["externalAddress"] is not null && a["action"]?.GetValue<string>() != "external_address") throw new ArgumentException("externalAddress is only supported for external_address");
                if (a["port"] is not null && a["action"]?.GetValue<string>() is not ("start" or "configure")) throw new ArgumentException("port is only supported for start/configure");
                switch (Required(a, "action").GetValue<string>())
                {
                    case "firewall_repair": throw new InvalidOperationException("Use asynchronous firewall repair");
                    case "start": throw new InvalidOperationException("Use asynchronous LAN start");
                    case "stop": app.LanSync.Stop(); break;
                    case "share": return app.LanSync.EnableRoot(Required(a, "folderId").GetValue<long>(), true);
                    case "unshare": return app.LanSync.EnableRoot(Required(a, "folderId").GetValue<long>(), false);
                    case "external_address": app.LanSync.SetExternalAddress(Required(a, "externalAddress").GetValue<string>()); break;
                    case "invite":
                        if (a["host"] is null && a["advertisedPort"] is not null) throw new ArgumentException("advertisedPort requires explicit host");
                        if (a["host"] is null && a["permissions"] is JsonObject legacy) LanPairingPolicy.RejectLegacyPermissions(legacy);
                        return new JsonObject { ["invitation"] = a["host"] is null ? app.LanSync.InviteExternal() : app.LanSync.Invite(a["host"]!.GetValue<string>(), a["advertisedPort"]?.GetValue<int>(), a["permissions"] as JsonObject, a["credentialDays"]?.GetValue<int>() ?? 90) };
                    case "cancel_task": return app.LanSync.CancelTask(Required(a, "jobId").GetValue<string>());
                    case "configure": app.LanSync.Configure(Required(a, "bindAddress").GetValue<string>(), Required(a, "port").GetValue<int>()); break;
                    case "authorize": app.LanSync.Authorize(Required(a, "deviceId").GetValue<string>(), Required(a, "permissions").AsObject(), a["credentialDays"]?.GetValue<int>() ?? 90); break;
                    case "revoke": app.LanSync.Revoke(Required(a, "deviceId").GetValue<string>()); break;
                    default: throw new ArgumentException("Unknown action");
                }
                return app.LanSync.Diagnostics();
            case "search_tracks":
                var snapshot = app.Library.Snapshot;
                var query = a["query"]?.GetValue<string>() ?? "";
                IEnumerable<Track> tracks = string.IsNullOrWhiteSpace(query) ? snapshot.Tracks : ListBuilder.Search(snapshot, query);
                if (a["folderId"] is { } folder) tracks = tracks.Where(t => t.FolderId == folder.GetValue<long>());
                if (a["artistKey"] is { } artist)
                {
                    var artistIds = snapshot.ArtistByKey.TryGetValue(artist.GetValue<string>(), out var ar)
                        ? ar.Tracks.Select(t => t.Id).ToHashSet() : [];
                    tracks = tracks.Where(t => artistIds.Contains(t.Id));
                }
                if (a["albumKey"] is { } album) tracks = tracks.Where(t => t.AlbumKey == album.GetValue<string>());
                if (a["tags"] is JsonArray requestedTags)
                {
                    var selectedTags = requestedTags.Select(t => t!.GetValue<string>()).ToArray();
                    var dimensions = selectedTags.Select(ListBuilder.DimensionOf).ToArray();
                    if (dimensions.Any(d => d is null) || dimensions.Distinct().Count() != dimensions.Length)
                        throw new ArgumentException("Select at most one tag per dimension");
                    if (ListBuilder.FilterOf(snapshot, selectedTags) is { } predicate) tracks = tracks.Where(predicate);
                }
                var annotation = a["annotation"]?.GetValue<string>() ?? (a["onlyManual"]?.GetValue<bool>() == true ? "manual" : "all");
                if(a["onlyManual"]?.GetValue<bool>() == true && annotation != "manual") throw new ArgumentException("onlyManual=true conflicts with annotation");
                if(ListBuilder.FilterOf(snapshot, AnnotationTokens(annotation)) is { } annotationFilter) tracks=tracks.Where(annotationFilter);
                return Paginate(SortSearch(tracks, a, app.Settings.Current), a, TrackJson);
            case "diagnose_analysis":
                var action = Required(a, "action").GetValue<string>();
                if (action == "start")
                {
                    if (a.ContainsKey("segmentIndex")) throw new ArgumentException("start rejects segmentIndex");
                    var target = Track(Required(a, "trackId").GetValue<long>());
                    var diagnosticPath = app.Library.PathOf(target) ?? throw new ArgumentException("Recording offline");
                    var signature = AnalysisFeature.Signature(target);
                    var diagnosticFile = new FileInfo(diagnosticPath);
                    if (!diagnosticFile.Exists || diagnosticFile.Length != target.Size || diagnosticFile.LastWriteTimeUtc.Ticks != target.Mtime)
                        throw new InvalidOperationException("Recording signature stale; rescan before diagnostics");
                    diagnostic.Start(target.Id, a["budgetSeconds"]?.GetValue<int>() ?? 60, async token =>
                    {
                        var output = await AnalysisDiagnostics.Run(diagnosticPath, target, token);
                        var current = app.Library.ByKey(target.TrackKey);
                        var file = new FileInfo(diagnosticPath);
                        if (current is null || AnalysisFeature.Signature(current) != signature ||
                            !file.Exists || file.Length != target.Size || file.LastWriteTimeUtc.Ticks != target.Mtime)
                            throw new InvalidOperationException("Recording changed during diagnostics");
                        return output;
                    });
                }
                else if (action == "result")
                {
                    if (a.Count != 2) throw new ArgumentException("result requires only action/segmentIndex");
                    return diagnostic.Read(Required(a, "segmentIndex").GetValue<int>());
                }
                else
                {
                    if (a.Count != 1) throw new ArgumentException("status/cancel accept only action");
                    if (action == "cancel") diagnostic.Cancel();
                }
                return diagnostic.Read();
            case "explain_analysis":
                var explained = Track(Required(a, "trackId").GetValue<long>());
                var explanation = app.SmartTags.Explain(explained);
                explanation["personalLearning"]=new JsonObject { ["heads"]=app.Preferences.Status()["heads"]!.DeepClone(),["enabled"]=app.Preferences.Status()["personalModelEnabled"]!.DeepClone(),["automaticSource"]=explanation["personal"]!.AsObject().Count>0?"PERSONAL_WITH_PUBLIC_FALLBACK":"PUBLIC_AUTO",["priority"]="MANUAL > ClassicalTitles(GENRE automatic) > validated personal head > public fallback",["legacyQuiet"]="NON_SPORT only; no CALMNESS inference" };
                if (a["includeReviews"]?.GetValue<bool>() == true)
                    explanation["reviews"] = new JsonArray(app.Db.TagReviews(explained.TrackKey).Select(r => JsonNode.Parse(r)).ToArray());
                return explanation;
            case "get_track":
                var detail = Track(Required(a, "trackId").GetValue<long>());
                return WithTags(TrackJson(detail), app.SmartTags.Read().GetValueOrDefault(detail.TrackKey));
            case "play_tracks":
                var ids = TrackIds(a);
                var start = a["startIndex"]?.GetValue<int>() ?? 0;
                CheckIndex(start, ids.Length);
                p.Play(null, ids, start, a["shuffle"]?.GetValue<bool>());
                return Status();
            case "playback":
                switch (a["action"]!.GetValue<string>())
                {
                    case "resume":
                        if (p.Queue.Items.Count == 0) throw new ArgumentException("Queue is empty; use play_tracks first");
                        if (p.CurrentTrack is null) p.PlayPause(); else p.Resume();
                        break;
                    case "pause": p.Pause(); break;
                    case "toggle": p.PlayPause(); break;
                    case "next": p.Next(); break;
                    case "previous": p.Previous(); break;
                    case "seek":
                        var seconds = Required(a, "seconds").GetValue<double>();
                        if (p.CurrentTrack is null) throw new ArgumentException("No current track");
                        if (p.Duration.TotalSeconds > 0 && seconds > p.Duration.TotalSeconds) throw new ArgumentException("seconds exceeds track duration");
                        if (!p.CanSeek) throw new ArgumentException("Current track is not seekable or output is not ready");
                        p.Seek(TimeSpan.FromSeconds(seconds)); break;
                }
                return Status();
            case "get_queue": return Queue(a);
            case "edit_queue":
                switch (a["action"]!.GetValue<string>())
                {
                    case "add": p.AddToQueue(TrackIds(a)); break;
                    case "next": p.PlayNext(TrackIds(a)); break;
                    case "clear": p.Queue.Clear(); break;
                    case "remove": p.Queue.RemoveAt(QueueIndex(a, "index")); break;
                    case "jump": p.JumpTo(QueueIndex(a, "index")); break;
                    case "move":
                        var from = QueueIndex(a, "index");
                        var to = QueueIndex(a, "toIndex");
                        p.Queue.Move(from, to); break;
                }
                return Queue(new JsonObject());
            case "set_play_mode":
                RequireAny(a, "shuffle", "repeat");
                if (a["shuffle"] is { } shuffle) p.SetShuffle(shuffle.GetValue<bool>());
                if (a["repeat"] is { } repeat) p.SetRepeat(Enum.Parse<RepeatMode>(repeat.GetValue<string>(), true));
                return Status();
            case "set_volume":
                RequireAny(a, "volume", "muted");
                if (a["volume"] is { } volume)
                {
                    if (!p.SetVolume(volume.GetValue<double>(), a["muted"]?.GetValue<bool>() ?? p.Muted))
                        throw new InvalidOperationException(p.VolumeDiagnostic ?? p.VolumeTip);
                }
                else p.SetMuted(a["muted"]!.GetValue<bool>());
                return Status();
            case "get_output": return Output();
            case "set_output":
                RequireAny(a, "device", "exclusive", "automaticFormat");
                if (a["automaticFormat"] is not null && (a["exclusive"]?.GetValue<bool>() ?? p.Exclusive))
                    throw new ArgumentException("automaticFormat applies to shared mode; switch to shared or include exclusive:false.");
                if (a["device"] is { } deviceNode)
                {
                    var device = deviceNode.GetValue<string>();
                    if (device != "auto" && !p.Devices.Any(d => d.name == device)) throw new ArgumentException("Unknown output device; use get_output");
                    app.Settings.Current.OutputDevice = device == "auto" ? null : device;
                    app.Settings.Current.OutputDeviceDescription = device == "auto" ? null : p.Devices.First(d => d.name == device).description;
                    app.Settings.Save("playback");
                    p.SetDevice(device == "auto" ? null : device);
                }
                if (a["exclusive"] is { } exclusive)
                {
                    p.SetExclusive(exclusive.GetValue<bool>());
                    if (p.Exclusive != exclusive.GetValue<bool>()) throw new InvalidOperationException(p.OutputSafetyMessage);
                }
                if (a["automaticFormat"] is { } automatic)
                    if (!p.SetAutomaticAudioFormat(automatic.GetValue<bool>())) throw new InvalidOperationException(p.SampleRateDiagnostic);
                return Output();
            case "list_playlists": return Paginate(app.Playlists.All, a, PlaylistJson);
            case "get_playlist":
                var playlist = Playlist(a);
                var entries = app.Playlists.Entries(playlist.Id);
                var result = Paginate(entries, a, e => new JsonObject
                {
                    ["index"] = e.Item.Position, ["trackKey"] = e.Item.TrackKey,
                    ["available"] = e.Track is not null && app.Library.PathOf(e.Track) is not null,
                    ["track"] = e.Track is null ? null : TrackJson(e.Track)
                });
                result["playlist"] = PlaylistJson(playlist);
                return result;
            case "edit_playlist": return EditPlaylist(a);
            case "list_folders":
                var localSyncInfo = app.GroupSync.LocalFolders().OfType<JsonObject>()
                    .ToDictionary(x => x["folderId"]!.GetValue<long>());
                return new JsonObject { ["folders"] = new JsonArray(app.Library.Snapshot.Folders.Select(f =>
                {
                    var obj = new JsonObject { ["id"] = f.Id, ["name"] = f.DisplayName, ["path"] = f.Root, ["available"] = f.Available };
                    if (localSyncInfo.TryGetValue(f.Id, out var info))
                    {
                        obj["syncEnabled"] = info["syncEnabled"]?.GetValue<bool>() ?? true;
                        obj["boundToMesh"] = info["boundToMesh"]?.GetValue<bool>() ?? false;
                        obj["meshName"] = info["meshName"]?.DeepClone();
                        obj["collectionId"] = info["collectionId"]?.DeepClone();
                    }
                    else
                    {
                        obj["syncEnabled"] = app.GroupSync.IsFolderSyncEnabled(f.Identity);
                        obj["boundToMesh"] = false;
                    }
                    if (app.Db.GetFolderPlayback(f.Id, "") is { } pb)
                    {
                        var track = app.Library.ByKey(pb.TrackKey);
                        obj["playback"] = new JsonObject
                        {
                            ["trackId"] = track?.Id,
                            ["trackKey"] = pb.TrackKey,
                            ["positionMs"] = pb.PositionMs,
                            ["updatedAt"] = pb.UpdatedAt,
                        };
                    }
                    else obj["playback"] = null;
                    return (JsonNode)obj;
                }).ToArray()) };
            case "add_folder":
                var path = a["path"]!.GetValue<string>();
                if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("path must be absolute");
                var check = app.Library.CheckFolder(path);
                if (check.Status == AddFolderStatus.NotFound) throw new ArgumentException("Folder does not exist");
                var replace = a["replaceChildren"]?.GetValue<bool>() ?? false;
                if (check.Status == AddFolderStatus.ContainsExisting && !replace) throw new ArgumentException("Folder contains registered children; set replaceChildren=true to replace them");
                if (check.Status is AddFolderStatus.AlreadyAdded or AddFolderStatus.AlreadyContained)
                    return new JsonObject { ["queued"] = false, ["status"] = check.Status.ToString() };
                _ = app.Library.AddFolderAsync(path, replace);
                return Queued();
            case "remove_folder":
                var folderId = a["folderId"]!.GetValue<long>();
                if (app.Library.Snapshot.Folder(folderId) is null) throw new ArgumentException("Unknown folderId");
                _ = app.Library.RemoveFolderAsync(folderId);
                return Queued();
            case "rescan_library": _ = app.Library.RescanAsync(a["full"]?.GetValue<bool>() ?? false); return Queued();
            case "song_columns": return app.SongColumnsControl?.Invoke(a) ?? throw new InvalidOperationException("Main window is not available");
            case "get_diagnostics": return new JsonObject
                {
                    ["version"] = typeof(McpTools).Assembly.GetName().Version?.ToString(), ["displayVersion"] = Update.UpdateService.CurrentVersionName,
                    ["buildTime"] = Update.UpdateService.BuildTimeText, ["protocolVersion"] = McpSession.ProtocolVersion,
                    ["processId"] = Environment.ProcessId, ["dataDirectory"] = Path.GetFullPath(AppPaths.DataDir),
                    ["processPath"] = Environment.ProcessPath,
                    ["lifecycle"] = LifecycleTimings.Diagnostics(),
                    ["frameworkDescription"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                    ["dotnetRuntime"] = DotnetRuntime(),
                    ["processArchitecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                    ["dynamicCodeSupported"] = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported,
                    ["tagWriting"] = Online.TagWriter.Diagnostics(),
                    ["typography"] = Typography.Diagnostics(),
                    ["appDirectory"] = AppPaths.AppDir, ["logsDirectory"] = AppPaths.LogsDir,
                    ["runtimeDirectory"] = AppContext.BaseDirectory,
                    ["portable"] = AppPaths.IsPortable, ["dataDirectorySource"] = AppPaths.DataDirectorySource,
                    ["modelsDirectory"] = Path.Combine(AppPaths.AppDir, "Models"),
                    ["preferencesDirectory"] = Path.Combine(AppPaths.AppDir, "Preferences"),
                    ["engineReady"] = p.EngineReady, ["lastPlaybackError"] = _lastPlayerError,
                    ["status"] = Status(), ["output"] = Output(),
                    ["lyricsPanel"] = app.LyricsPanel?.Diagnostics() ?? new JsonObject { ["created"] = false },
                    ["artistList"] = app.ArtistList?.Diagnostics() ?? new JsonObject { ["created"] = false },
                    ["songVisibility"] = app.SongVisibility?.Diagnostics() ?? new JsonObject { ["created"] = false },
                    ["rememberedVisibility"] = app.RememberedVisibility?.Diagnostics() ?? new JsonObject { ["created"] = false },
                    ["queueVisibility"] = app.QueueVisibility?.Diagnostics() ?? new JsonObject { ["created"] = false },
                    ["queueSource"] = QueueSourceState(),
                    ["resourceBatch"] = app.Online?.Batches.Diagnostics() ?? new JsonObject { ["state"] = "unavailable", ["busy"] = false },
                    ["mainLayout"] = app.MainLayoutDiagnostics?.Invoke() ?? new JsonObject { ["created"] = false },
                    ["folderNavigation"] = app.FolderExpansion.Diagnostics(app.Navigation?.Nav),
                    ["songFilter"] = FilterDiagnostics(),
                    ["singingLanguages"] = app.SingingLanguages.Read(),
                    ["externalFiles"] = app.ExternalFiles?.Diagnostics() ?? new JsonObject { ["state"] = "unavailable" }
                };
            case "get_logs": return Logs(a);
            case "show_window": Shell.Current.ShowMainWindow(); return new JsonObject { ["shown"] = true };
            case "settings_window": return SettingsWindowAction(a);
            case "capture_window": return CaptureWindowAction(a);
            default: throw new ArgumentException("Unknown tool: " + name);
        }
    }

    void OnError(string message) => _lastPlayerError = message;

    MainWindow RequireMainWindow() => app.MainWindow ?? Shell.Current?.Main ?? throw new InvalidOperationException("Main window not ready");

    static JsonArray SettingsSectionList() => new(SettingsWindow.RegisteredSections().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    static bool IsInsideDirectory(string filePath, string directory)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    static string ResolveCapturePath(string? requestedPath, string prefix)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
            return Path.Combine(Path.GetTempPath(), $"jeekmusic-{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png");
        var targetPath = Path.GetFullPath(requestedPath);
        if (!targetPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || (!IsInsideDirectory(targetPath, Path.GetTempPath()) && !IsInsideDirectory(targetPath, AppPaths.DataDir)))
            throw new ArgumentException("Capture path must be a .png inside temp or app data directory");
        return targetPath;
    }

    static JsonObject SettingsWindowState(SettingsWindow? win) => new()
    {
        ["open"] = win is not null,
        ["selectedSection"] = win?.SelectedSection,
        ["sections"] = SettingsSectionList(),
        ["scrollY"] = win?.ScrollOffsetY ?? 0.0,
        ["scrollMaxY"] = win?.ScrollMaxY ?? 0.0,
        ["viewportHeight"] = win?.ScrollViewportHeight ?? 0.0
    };

    JsonObject SettingsWindowAction(JsonObject a)
    {
        var winAction = Required(a, "action").GetValue<string>();
        if (winAction == "close")
        {
            SettingsWindow.CloseOpen();
            return SettingsWindowState(null);
        }
        if (winAction == "status") return SettingsWindowState(SettingsWindow.OpenInstance);
        var section = a["section"]?.GetValue<string>();
        if (section is not null && !SettingsWindow.RegisteredSections().Contains(section, StringComparer.Ordinal))
            throw new ArgumentException($"Unknown settings section: {section}");
        if (winAction == "open")
        {
            var main = RequireMainWindow();
            SettingsWindow.ShowFor(main, section, activate: a["activate"]?.GetValue<bool>() == true);
            var win = SettingsWindow.OpenInstance ?? throw new InvalidOperationException("Failed to open Settings window");
            if (section is not null && !win.TrySelect(section)) throw new ArgumentException($"Unknown settings section: {section}");
            if (a["scrollY"]?.GetValue<double>() is { } y) win.ScrollToY(y);
            return SettingsWindowState(win);
        }
        if (winAction == "capture")
        {
            var win = SettingsWindow.OpenInstance ?? throw new InvalidOperationException("Settings window is not open");
            if (section is not null && !win.TrySelect(section)) throw new ArgumentException($"Unknown settings section: {section}");
            if (a["scrollY"]?.GetValue<double>() is { } y) win.ScrollToY(y);
            var targetPath = ResolveCapturePath(a["path"]?.GetValue<string>(), "settings");
            var (w, h, scale) = win.RenderToPng(targetPath);
            var result = SettingsWindowState(win);
            result["captured"] = true;
            result["path"] = targetPath;
            result["width"] = w;
            result["height"] = h;
            result["scale"] = scale;
            return result;
        }
        throw new ArgumentException("Unknown action: " + winAction);
    }

    JsonObject CaptureWindowAction(JsonObject a)
    {
        var target = a["target"]?.GetValue<string>() ?? "main";
        var scale = a["scale"]?.GetValue<double>();
        var targetPath = ResolveCapturePath(a["path"]?.GetValue<string>(), target);
        if (target == "main")
        {
            if (a.ContainsKey("section") || a.ContainsKey("scrollY") || a.ContainsKey("closeAfter"))
                throw new ArgumentException("section, scrollY and closeAfter are only supported for target=settings");
            var main = RequireMainWindow();
            var (w, h, usedScale) = WindowCapture.RenderToPng(main, targetPath, scale);
            return new JsonObject
            {
                ["captured"] = true, ["target"] = "main", ["path"] = targetPath,
                ["width"] = w, ["height"] = h, ["scale"] = usedScale
            };
        }
        if (target == "settings")
        {
            var section = a["section"]?.GetValue<string>();
            if (section is not null && !SettingsWindow.RegisteredSections().Contains(section, StringComparer.Ordinal))
                throw new ArgumentException($"Unknown settings section: {section}");
            var wasOpen = SettingsWindow.OpenInstance is not null;
            if (!wasOpen) SettingsWindow.ShowFor(RequireMainWindow(), section, activate: false);
            var win = SettingsWindow.OpenInstance ?? throw new InvalidOperationException("Settings window is not open");
            try
            {
                if (section is not null && !win.TrySelect(section)) throw new ArgumentException($"Unknown settings section: {section}");
                if (a["scrollY"]?.GetValue<double>() is { } y) win.ScrollToY(y);
                var (w, h, usedScale) = win.RenderToPng(targetPath, scale);
                var result = SettingsWindowState(win);
                result["captured"] = true;
                result["target"] = "settings";
                result["path"] = targetPath;
                result["width"] = w;
                result["height"] = h;
                result["scale"] = usedScale;
                return result;
            }
            finally
            {
                if (a["closeAfter"]?.GetValue<bool>() == true) SettingsWindow.CloseOpen();
            }
        }
        throw new ArgumentException("Unknown target: " + target);
    }

    static JsonObject DotnetRuntime()
    {
        var dynamicCode = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
        var directory = dynamicCode ? Path.TrimEndingDirectorySeparator(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()) : null;
        var kind = !dynamicCode ? "native-aot" : string.Equals(directory, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase) ? "self-contained" : "framework-dependent";
        return new JsonObject { ["kind"] = kind, ["directory"] = directory, ["version"] = Environment.Version.ToString() };
    }

    JsonObject FetchResources(JsonObject a)
    {
        var feature = app.Online ?? throw new InvalidOperationException("Online resource service is not ready");
        var action = Required(a, "action").GetValue<string>();
        if (action != "start")
        {
            if (a.Count != 1) throw new ArgumentException("status/cancel accept only action");
            if (action == "cancel") feature.Batches.Cancel();
            else if (action != "status") throw new ArgumentException("Unknown action");
        }
        else
        {
            var kind = Required(a, "kind").GetValue<string>() switch
            { "covers" => DownloadKind.Covers, "lyrics" => DownloadKind.Lyrics, _ => throw new ArgumentException("Unknown kind") };
            var scope = Required(a, "scope").GetValue<string>();
            Track[] tracks;
            string source;
            if (scope == "current_list")
            {
                if (a.ContainsKey("trackIds")) throw new ArgumentException("current_list rejects trackIds");
                var vm = app.Navigation ?? throw new InvalidOperationException("Song list is not ready");
                if (vm.ComputingRows) throw new InvalidOperationException("Song list is computing; retry when ready");
                tracks = vm.CaptureResourceTracks();
                source = vm.ContentTitle;
            }
            else if (scope == "track_ids")
            {
                tracks = Required(a, "trackIds").AsArray().Select(n => Track(n!.GetValue<long>())).ToArray();
                source = "trackIds";
            }
            else throw new ArgumentException("Unknown scope");
            if (!(kind == DownloadKind.Covers ? app.Settings.Current.OnlineCovers : app.Settings.Current.OnlineLyrics))
                throw new InvalidOperationException("Online access for this resource kind is disabled; enable it in settings first");
            var job = feature.Batches.Reserve(tracks, kind, scope, source);
            _ = feature.Batches.Run(job);
        }
        var result = feature.Batches.Diagnostics();
        result["currentList"] = app.Navigation is { } navigation ? new JsonObject
        {
            ["ready"] = !navigation.ComputingRows, ["source"] = navigation.CurrentSource?.Encode(),
            ["title"] = navigation.ContentTitle, ["availableSongCount"] = navigation.CaptureResourceTracks().Length,
            ["tagFilter"] = new JsonArray(navigation.TagFilter.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["annotation"] = ListBuilder.AnnotationOf(navigation.TagFilter),
            ["rowsGeneration"] = navigation.RowsGeneration
        } : null;
        return result;
    }

    static string[] AnnotationTokens(string annotation) => annotation switch {
        "all" => [], "manual" => ["MANUAL"], "unannotated" => ["UNANNOTATED"],
        _ => throw new ArgumentException("Unknown annotation state")
    };

    JsonObject SingingLanguages(JsonObject a)
    {
        var action=Required(a,"action").GetValue<string>();
        string[] allowed=action switch {
            "status"=>["action","trackIds","offset","limit"], "prepare"=>["action","downloadConfirmed"],
            "cancel"=>["action"], "set"=>["action","trackIds","value"],
            "start"=>["action","scope","trackIds","downloadConfirmed","force"],
            _=>throw new ArgumentException("Unknown vocal-language action") };
        if(a.Any(kv=>!allowed.Contains(kv.Key))) throw new ArgumentException("Unexpected parameter for vocal-language action");
        Track[] ResolveIds() {
            var ids=Required(a,"trackIds").AsArray().Select(n=>n!.GetValue<long>()).Distinct().ToArray();
            if(ids.Length is <1 or >1000) throw new ArgumentException("Select 1–1000 library tracks");
            return ids.Select(id=>app.Library.ById(id)??throw new ArgumentException("Track not found")).ToArray();
        }
        var service=app.SingingLanguages;
        Track[]? selected=null;
        if(action=="prepare") service.Prepare(a["downloadConfirmed"]?.GetValue<bool>()==true);
        if(action=="cancel") service.Cancel();
        if(action=="set") { selected=ResolveIds(); service.SetManual(selected,Required(a,"value").GetValue<string>()); }
        if(action=="start") {
            var scope=Required(a,"scope").GetValue<string>();
            if(scope!="track_ids" && a.ContainsKey("trackIds")) throw new ArgumentException("trackIds requires scope=track_ids");
            selected=scope switch {
                "library"=>app.Library.Snapshot.Tracks.ToArray(), "track_ids"=>ResolveIds(),
                "current_list"=>app.Navigation is { ComputingRows:false } navigation?navigation.CaptureResourceTracks():throw new InvalidOperationException("List computing or unavailable"),
                _=>throw new ArgumentException("Unknown vocal-language scope") };
            service.Start(selected,a["downloadConfirmed"]?.GetValue<bool>()==true,a["force"]?.GetValue<bool>()==true);
        }
        var result=service.Read();
        if(action is "status" or "set") {
            selected??=a.ContainsKey("trackIds")?ResolveIds():app.Library.Snapshot.Tracks.ToArray();
            var offset=a["offset"]?.GetValue<int>()??0;
            var limit=a["limit"]?.GetValue<int>()??50;
            var pageTracks=selected.Skip(offset).Take(limit).ToArray();
            var pageLanguages=app.Library.Db.Languages(pageTracks);
            var items=new JsonArray(pageTracks.Select(t=>(JsonNode)new JsonObject { ["trackId"]=t.Id,["language"]=pageLanguages.GetValueOrDefault(t.TrackKey)?.ToJson() }).ToArray());
            result["tracks"]=new JsonObject { ["total"]=selected.Length,["offset"]=offset,
                ["nextOffset"]=offset+pageTracks.Length<selected.Length?(int?)(offset+pageTracks.Length):null,["items"]=items };
        }
        return result;
    }

    JsonObject FilterDiagnostics() => new() {
        ["annotation"]=ListBuilder.AnnotationOf(app.Settings.Current.TagFilter),
        ["tagFilter"]=new JsonArray(app.Settings.Current.TagFilter.Select(t=>(JsonNode?)JsonValue.Create(t)).ToArray()),
        ["policy"]="current-effective-MANUAL-any-four-dimensions-complement",
        ["learningAnswersIncluded"]=false,
        ["singingLanguagePolicy"]=SingingLanguage.Policy,
        ["unknownLanguageMatchesNegatives"]=false,
        ["ready"]=app.Navigation is { ComputingRows:false },
        ["rowCount"]=app.Navigation is { ComputingRows:false } n ? n.Rows.Count : null
    };

    JsonObject SongFilter(JsonObject a)
    {
        var navigation=app.Navigation ?? throw new InvalidOperationException("Main navigation unavailable");
        var action=Required(a,"action").GetValue<string>();
        if(action=="set") {
            if(!a.ContainsKey("annotation") && !a.ContainsKey("tags")) throw new ArgumentException("set requires annotation or tags");
            var tags=a["tags"] is JsonArray values ? values.Select(v=>v!.GetValue<string>()).ToArray()
                : navigation.TagFilter.Where(t=>ListBuilder.DimensionOf(t)!=null).ToArray();
            var dimensions=tags.Select(ListBuilder.DimensionOf).ToArray();
            if(dimensions.Any(d=>d==null) || dimensions.Distinct().Count()!=dimensions.Length) throw new ArgumentException("Select at most one tag per dimension");
            var state=a["annotation"]?.GetValue<string>() ?? ListBuilder.AnnotationOf(navigation.TagFilter);
            navigation.SetTagFilter(tags.Concat(AnnotationTokens(state)));
        }
        else if(action!="status" || a.ContainsKey("annotation") || a.ContainsKey("tags")) throw new ArgumentException("status accepts only action and paging");
        var result=Paginate(navigation.CaptureResourceTracks(),a,TrackJson);
        result["ready"]=!navigation.ComputingRows;
        result["rowCount"]=navigation.Rows.Count;
        result["source"]=navigation.CurrentSource?.Encode();
        result["annotation"]=ListBuilder.AnnotationOf(navigation.TagFilter);
        result["tags"]=new JsonArray(navigation.TagFilter.Where(t=>ListBuilder.DimensionOf(t)!=null).Select(t=>(JsonNode?)JsonValue.Create(t)).ToArray());
        return result;
    }

    JsonObject Status()
    {
        var p = app.Player;
        return new JsonObject
        {
            ["playing"] = p.IsPlaying, ["idle"] = p.IsIdle, ["positionSeconds"] = p.Position.TotalSeconds,
            ["durationSeconds"] = p.Duration.TotalSeconds, ["volume"] = p.Volume, ["muted"] = p.Muted,
            ["output"] = VolumeState(p),
            ["shuffle"] = p.Queue.Shuffle, ["repeat"] = p.Queue.Repeat.ToString().ToLowerInvariant(),
            ["queueIndex"] = p.Queue.CurrentIndex, ["queueCount"] = p.Queue.Items.Count,
            ["track"] = p.CurrentTrack is { } track ? TrackJson(track) : null,
            ["scanning"] = app.Library.Scanning, ["trackCount"] = app.Library.Snapshot.Tracks.Count,
            ["snapshotVersion"] = app.Library.Snapshot.Version, ["unsupportedCount"] = app.Library.UnsupportedCount
        };
    }

    JsonObject TrackJson(Track t) => new()
    {
        ["id"] = t.Id, ["trackKey"] = t.TrackKey, ["folderId"] = t.FolderId, ["dir"] = t.Dir, ["title"] = t.Title,
        ["titleTag"] = t.TitleTag, ["artistTag"] = t.ArtistRaw?.Replace("\0", " / "),
        ["albumArtist"] = t.AlbumArtist, ["fileTagsSupported"] = FileTag.Supported(t),
        ["artists"] = new JsonArray(t.Artists.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        ["artistKeys"] = new JsonArray(t.Artists.Select(s => (JsonNode?)JsonValue.Create(Core.Library.ArtistSplitter.NameKey(s))).ToArray()),
        ["artist"] = t.ArtistDisplay, ["album"] = t.Album, ["albumKey"] = t.AlbumKey,
        ["durationMs"] = t.DurationMs, ["path"] = app.Library.PathOf(t), ["fileName"] = t.FileName,
        ["trackNo"] = t.TrackNo, ["discNo"] = t.DiscNo, ["year"] = t.Year, ["genre"] = t.Genre,
        ["codec"] = t.Codec, ["sampleRate"] = t.SampleRate, ["bitsPerSample"] = t.BitsPerSample,
        ["channels"] = t.Channels, ["cueTrackNo"] = t.CueTrackNo,
        ["mtimeUtcTicks"] = t.Mtime, ["modifiedUtc"] = FileModified.Utc(t.Mtime)?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["modifiedLocal"] = Text.Modified(t.Mtime),
        ["singingLanguage"] = app.Library.Snapshot.Languages.GetValueOrDefault(t.TrackKey)?.ToJson(),
        ["tags"] = app.Library.Snapshot.Tags.TryGetValue(t.TrackKey, out var tags)
            ? new JsonObject { ["mood"] = tags.Mood, ["voice"] = tags.Voice, ["genre"] = tags.Genre, ["calmness"] = tags.Calmness } : null,
        ["tagSources"] = Sources(tags)
    };

    static JsonObject WithTags(JsonObject track, SongTags? tags)
    {
        track["tags"] = tags is null ? null : new JsonObject { ["mood"] = tags.Mood, ["voice"] = tags.Voice, ["genre"] = tags.Genre, ["calmness"] = tags.Calmness };
        track["tagSources"] = Sources(tags);
        return track;
    }

    static JsonObject Sources(SongTags? tags) => new()
    {
        ["mood"] = tags?.Source("MOOD"),
        ["voice"] = tags?.Source("VOICE"),
        ["genre"] = tags?.Source("GENRE"),
        ["calmness"] = tags?.Source("CALMNESS"),
    };

    internal static List<Track> SortSearch(IEnumerable<Track> tracks, JsonObject args, Settings.AppSettings settings) =>
        ListBuilder.Sort(tracks.ToList(), ListKind.Search,
            args["sort"] is { } sort ? Enum.Parse<SongSort>(sort.GetValue<string>()) : settings.SongSort,
            args["reverse"]?.GetValue<bool>() ?? (args.ContainsKey("sort") ? false : settings.SortDescending));

    JsonObject Queue(JsonObject a)
    {
        var q = app.Player.Queue;
        var result = Paginate(q.Items.Select((e, i) => (entry: e, index: i)).ToList(), a, item => new JsonObject
        {
            ["index"] = item.index, ["trackId"] = item.entry.TrackId, ["manual"] = item.entry.Manual,
            ["track"] = app.Library.ById(item.entry.TrackId) is { } track ? TrackJson(track) : null
        });
        result["currentIndex"] = q.CurrentIndex;
        result["sourceState"] = QueueSourceState();
        return result;
    }

    JsonObject QueueSourceState() => new()
    {
        ["context"] = ContextJson(app.Player.Queue.Context),
        ["pendingContext"] = ContextJson(app.Player.PendingSourceContext),
        ["revision"] = app.Player.SourceSwitchRevision, ["status"] = app.Player.SourceSwitchStatus,
        ["sourceAnchorIndex"] = app.Player.Queue.SourceAnchorIndex
    };

    static JsonObject? ContextJson(QueueContext? context)
    {
        if (context is null) return null;
        var result = context.Source switch
        {
            QueueSource.Folder f => new JsonObject { ["kind"] = "folder", ["folderId"] = f.FolderId, ["dir"] = f.Dir, ["recursive"] = false },
            QueueSource.Artist a => new JsonObject { ["kind"] = "artist", ["artistKey"] = a.NameKey },
            QueueSource.Album a => new JsonObject { ["kind"] = "album", ["albumKey"] = a.AlbumKey },
            QueueSource.Playlist p => new JsonObject { ["kind"] = "playlist", ["playlistId"] = p.PlaylistId },
            QueueSource.Search s => new JsonObject { ["kind"] = "search", ["query"] = s.Query },
            QueueSource.TemporaryFolder f => new JsonObject { ["kind"] = "temporary-folder", ["path"] = f.Path },
            _ => new JsonObject()
        };
        result["title"] = context.Title;
        return result;
    }

    JsonObject Output()
    {
        var p = app.Player;
        p.RefreshRateCapabilities();
        var f = p.Format;
        return new JsonObject
        {
            ["device"] = p.Device ?? "auto", ["exclusive"] = p.Exclusive,
            ["volumeState"] = VolumeState(p),
            ["sampleRate"] = SampleRateState(p),
            ["audioFormat"] = AudioFormatState(p),
            ["devices"] = new JsonArray(p.Devices.Select(d => (JsonNode)new JsonObject { ["id"] = d.name, ["description"] = d.description }).ToArray()),
            ["format"] = new JsonObject { ["codec"] = f.Codec, ["fileRate"] = f.FileRate, ["fileFormat"] = f.FileFormat,
                ["deviceRate"] = f.DeviceRate, ["deviceFormat"] = f.DeviceFormat, ["deviceChannels"] = f.DeviceChannels, ["ao"] = f.Ao, ["resampled"] = f.Resampled }
        };
    }

    internal static JsonObject SampleRateState(Playback.PlayerService p) => new()
    {
        ["mode"] = p.Exclusive ? "native" : p.SampleRateMode,
        ["outputState"] = AudioFormatDisplay.OutputState(p),
        ["automaticFormat"] = p.AutomaticAudioFormat,
        ["requestedRate"] = p.RequestedSampleRate,
        ["actualRate"] = p.IsIdle ? null : p.ActualSampleRate, ["applied"] = !p.IsIdle && p.SampleRateApplied,
        ["mixRate"] = p.RateCapabilities.MixRate, ["mixChannels"] = p.RateCapabilities.Channels,
        ["canSetShared"] = p.RateCapabilities.CanSetShared,
        ["sharedRates"] = new JsonArray(p.RateCapabilities.SharedRates.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        ["exclusiveRates"] = new JsonArray(p.RateCapabilities.ExclusiveRates.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        ["discovery"] = "driver-exact-standard-rates-plus-source-and-current; channel-layout-specific",
        ["sharedSemantics"] = "windows-endpoint-mix-format; affects-other-apps",
        ["diagnostic"] = p.SampleRateDiagnostic ?? p.FormatConversion ?? p.RateCapabilities.Diagnostic
    };

    internal static JsonObject AudioFormatState(Playback.PlayerService p)
    {
        var source = p.SourceFormat;
        return new()
        {
            ["automaticFormat"] = p.AutomaticAudioFormat, ["activePolicy"] = p.Exclusive ? "exclusive-native" : p.AutomaticAudioFormat ? "shared-automatic" : "windows-current",
            ["outputState"] = AudioFormatDisplay.OutputState(p),
            ["displaySummary"] = AudioFormatDisplay.Summary(p), ["resampled"] = p.OutputResampled, ["hasWarning"] = p.HasOutputFormatWarning,
            ["applied"] = !p.IsIdle && p.AudioFormatApplied,
            ["source"] = new JsonObject { ["sampleRate"] = source.SampleRate, ["bits"] = source.Bits, ["precision"] = source.Precision,
                ["channels"] = source.Channels, ["channelMask"] = source.ChannelMask, ["layout"] = source.Layout, ["layoutKnown"] = source.ChannelMask is not null },
            ["clientStream"] = new JsonObject { ["sampleRate"] = p.Format.DeviceRate, ["sampleFormat"] = p.Format.DeviceFormat,
                ["channels"] = p.Format.DeviceChannels, ["semantics"] = "client-stream; not-device-effective-bit-depth" },
            ["actualDevice"] = p.IsIdle ? null : p.Exclusive ? new JsonObject { ["sampleRate"] = p.ActualSampleRate, ["containerBits"] = null, ["validBits"] = null,
                ["channels"] = p.Format.DeviceChannels, ["layout"] = null, ["readback"] = "exclusive-stream-rate; backend-does-not-expose-negotiated-valid-bits" } : DeviceFormatJson(p.ActualDeviceFormat),
            ["windowsDeviceDefault"] = DeviceFormatJson(p.RateCapabilities.DeviceFormat),
            ["windowsMix"] = DeviceFormatJson(p.RateCapabilities.MixFormat),
            ["selected"] = DeviceFormatJson(p.SelectedDeviceFormat),
            ["temporaryFormat"] = new JsonObject
            {
                ["pausedOutputReleased"] = p.PausedOutputReleased, ["restoreStatus"] = p.FormatRestoreStatus,
                ["restoreReason"] = p.FormatRestoreReason, ["diagnostic"] = p.FormatRestoreDiagnostic,
                ["ownershipPolicy"] = "per-endpoint-control-lease; restore-only-if-device-and-mix-still-equal-last-successful-application",
                ["owners"] = new JsonArray(p.TemporaryFormats.Select(o => (JsonNode)new JsonObject
                {
                    ["deviceId"] = o.DeviceId, ["baselineDevice"] = DeviceFormatJson(o.BaselineDevice), ["baselineMix"] = DeviceFormatJson(o.BaselineMix),
                    ["lastAppliedDevice"] = DeviceFormatJson(o.AppliedDevice), ["lastAppliedMix"] = DeviceFormatJson(o.AppliedMix)
                }).ToArray())
            },
            ["supportedFormats"] = new JsonArray((p.RateCapabilities.SupportedFormats ?? []).Select(f => (JsonNode)DeviceFormatJson(f)!).ToArray()),
            ["capabilityDiscovery"] = "exact-complete-tuples; standard-rates-plus-source/current; only-known-source-and-current-device-layouts",
            ["deviceReadback"] = "IPropertyStore.PKEY_AudioEngine_DeviceFormat; independent-of-client-float-format",
            ["conversion"] = p.FormatConversion, ["diagnostic"] = p.SampleRateDiagnostic,
            ["capabilityDiagnostic"] = p.RateCapabilities.Diagnostic
        };
    }

    internal static JsonObject? DeviceFormatJson(Playback.EndpointAudioFormat? f) => f is null ? null : new()
    {
        ["sampleRate"] = f.SampleRate, ["containerBits"] = f.ContainerBits, ["validBits"] = f.ValidBits,
        ["sampleKind"] = f.SampleKind, ["channels"] = f.Channels, ["channelMask"] = f.ChannelMask, ["layout"] = f.Layout
    };

    internal static JsonObject VolumeState(Playback.PlayerService p) => new()
    {
        ["semantics"] = "endpoint-master", ["muteScope"] = "player",
        ["actualDeviceId"] = p.ActualDeviceId, ["endpointVolume"] = p.EndpointVolumeValue,
        ["endpointMuted"] = p.EndpointMuted, ["volumeAvailable"] = p.VolumeAvailable,
        ["endpointReadPending"] = p.EndpointReadPending,
        ["hardwareVolume"] = p.HardwareVolume, ["hardwareMute"] = p.HardwareMute,
        ["sessionVolume"] = p.SessionVolume, ["sessionMuted"] = p.SessionMuted,
        ["sessionPolicy"] = "preserve-external-block-exclusive",
        ["hardwareVolumeConfirmationRequired"] = p.HardwareVolumeConfirmationRequired,
        ["outputPending"] = p.OutputPending, ["blockReason"] = p.OutputBlockReason,
        ["diagnostic"] = p.VolumeDiagnostic
    };

    JsonObject EditPlaylist(JsonObject a)
    {
        var action = a["action"]!.GetValue<string>();
        if (action == "create")
        {
            var id = app.Playlists.Create(Required(a, "name").GetValue<string>());
            return PlaylistJson(app.Playlists.Get(id)!);
        }
        var playlist = Playlist(a);
        switch (action)
        {
            case "rename": app.Playlists.Rename(playlist.Id, Required(a, "name").GetValue<string>()); break;
            case "delete": app.Playlists.Delete(playlist.Id); return new JsonObject { ["deleted"] = true, ["playlistId"] = playlist.Id };
            case "add": app.Playlists.Add(playlist.Id, TrackIds(a).Select(Track)); break;
            case "remove":
            case "move":
                var positions = Required(a, "positions").AsArray().Select(n => n!.GetValue<int>()).ToArray();
                var count = app.Playlists.Entries(playlist.Id).Count;
                foreach (var position in positions) CheckIndex(position, count);
                if (action == "remove") app.Playlists.Remove(playlist.Id, positions);
                else
                {
                    var target = Required(a, "target").GetValue<int>();
                    if (target < 0 || target > count) throw new ArgumentException("target out of range");
                    app.Playlists.Move(playlist.Id, positions, target);
                }
                break;
        }
        return PlaylistJson(app.Playlists.Get(playlist.Id)!);
    }

    static JsonObject PlaylistJson(Playlist p) => new() { ["id"] = p.Id, ["uid"] = p.Uid, ["name"] = p.Name, ["createdAt"] = p.CreatedAt, ["updatedAt"] = p.UpdatedAt };
    Playlist Playlist(JsonObject a) => app.Playlists.Get(Required(a, "playlistId").GetValue<long>()) ?? throw new ArgumentException("Unknown playlistId");
    Track Track(long id) => app.Library.ById(id) ?? throw new ArgumentException("Unknown trackId: " + id);

    long[] TrackIds(JsonObject a)
    {
        var ids = Required(a, "trackIds").AsArray().Select(n => n!.GetValue<long>()).ToArray();
        foreach (var id in ids)
        {
            var track = Track(id);
            if (app.Library.PathOf(track) is not { } path || !File.Exists(path)) throw new ArgumentException("Track unavailable: " + id);
        }
        return ids;
    }

    int QueueIndex(JsonObject a, string key)
    {
        var index = Required(a, key).GetValue<int>();
        CheckIndex(index, app.Player.Queue.Items.Count);
        return index;
    }

    static void CheckIndex(int index, int count)
    {
        if (index < 0 || index >= count) throw new ArgumentException($"Index {index} out of range (count {count})");
    }

    static JsonNode Required(JsonObject a, string key) => a[key] ?? throw new ArgumentException("Missing argument: " + key);
    static void RequireAny(JsonObject a, params string[] keys)
    {
        if (!keys.Any(a.ContainsKey)) throw new ArgumentException("Provide at least one of: " + string.Join(", ", keys));
    }

    static JsonObject Paginate<T>(IReadOnlyList<T> items, JsonObject a, Func<T, JsonObject> convert)
    {
        var offset = a["offset"]?.GetValue<int>() ?? 0;
        var limit = a["limit"]?.GetValue<int>() ?? 50;
        var page = items.Skip(offset).Take(limit).Select(convert).Cast<JsonNode>().ToArray();
        return new JsonObject { ["total"] = items.Count, ["offset"] = offset,
            ["nextOffset"] = offset + page.Length < items.Count ? (int?)(offset + page.Length) : null, ["items"] = new JsonArray(page) };
    }

    JsonObject Queued() => new() { ["queued"] = true, ["snapshotVersion"] = app.Library.Snapshot.Version };

    static JsonObject Logs(JsonObject a)
    {
        var kind = a["kind"]?.GetValue<string>() ?? "app";
        var count = a["lines"]?.GetValue<int>() ?? 50;
        var path = Path.Combine(AppPaths.LogsDir, kind + ".log");
        if (!File.Exists(path)) return new JsonObject { ["kind"] = kind, ["text"] = "" };
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var offset = Math.Max(0, stream.Length - 64 * 1024);
        stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (offset > 0) reader.ReadLine(); // 跳过从中间开始的 UTF-8 字符和半行。
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(count);
        return new JsonObject { ["kind"] = kind, ["text"] = string.Join('\n', lines) };
    }
}
