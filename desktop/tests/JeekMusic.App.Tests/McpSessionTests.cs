using System.Text.Json.Nodes;
using JeekMusic.Automation;

namespace JeekMusic.App.Tests;

public sealed class McpSessionTests
{
    [Fact]
    public void ArtistCoverSchemaUsesLibraryKeysAndRejectsArbitraryFiles()
    {
        var tool = McpTools.BuildCatalog().Single(t => t!["name"]!.GetValue<string>() == "artist_cover")!;
        Assert.Contains("artistCoverProtocol=1", tool["description"]!.GetValue<string>());
        Assert.Contains("waitingForTrack", tool["description"]!.GetValue<string>());
        var schema = tool["inputSchema"]!.AsObject();
        McpSession.Validate(new() { ["artistKey"] = "", ["action"] = "reset" }, schema);
        McpSession.Validate(new() { ["action"] = "set", ["trackId"] = 1L }, schema);
        McpSession.Validate(new() { ["artistKey"] = "artist", ["action"] = "set", ["trackId"] = 1L }, schema);
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new() { ["action"] = "status" }, schema));
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new() { ["artistKey"] = "a", ["action"] = "set", ["path"] = "x.jpg" }, schema));
    }

    [Fact]
    public void AppearanceCatalogSupportsIndependentModeAndColorChanges()
    {
        var tools = McpTools.BuildCatalog();
        var get = tools.Single(t => t!["name"]!.GetValue<string>() == "get_appearance")!;
        Assert.True(get["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        var schema = tools.Single(t => t!["name"]!.GetValue<string>() == "set_appearance")!["inputSchema"]!.AsObject();
        McpSession.Validate(new() { ["mode"] = "system" }, schema);
        foreach (var color in Enum.GetValues<JeekMusic.Settings.ThemeColor>())
            McpSession.Validate(new() { ["color"] = color.ToString().ToLowerInvariant() }, schema);
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new(), schema));
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new() { ["color"] = "unknown" }, schema));
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new() { ["mode"] = "ocean" }, schema));
    }

    [Fact]
    public void ExternalFileCatalogRequiresBoundedPathsAndDocumentsPlaybackBeforeDirectoryRead()
    {
        var tool = McpTools.BuildCatalog().Single(t => t!["name"]!.GetValue<string>() == "open_files")!;
        var schema = tool["inputSchema"]!;
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.Equal("paths", Assert.Single(schema["required"]!.AsArray())!.GetValue<string>());
        Assert.Equal(1000, schema["properties"]!["paths"]!["maxItems"]!.GetValue<int>());
        Assert.Contains("before reading", tool["description"]!.GetValue<string>());
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new() { ["paths"] = new JsonArray() }, schema.AsObject()));
        Assert.Throws<ArgumentException>(() => McpSession.Validate(new() { ["paths"] = new JsonArray(123) }, schema.AsObject()));
    }

    [Fact]
    public void AnnotationCatalogHasCompatibleSearchAndSharedCurrentListSchema()
    {
        var catalog=McpTools.BuildCatalog();
        foreach(var name in new[] { "search_tracks","song_filter" }) {
            var tool=catalog.Single(t=>t!["name"]!.GetValue<string>()==name)!;
            Assert.Equal(new[] { "all","manual","unannotated" },tool["inputSchema"]!["properties"]!["annotation"]!["enum"]!.AsArray().Select(v=>v!.GetValue<string>()));
            Assert.Contains("sealed",tool["description"]!.GetValue<string>(),StringComparison.OrdinalIgnoreCase);
        }
        var search=catalog.Single(t=>t!["name"]!.GetValue<string>()=="search_tracks")!;
        Assert.Equal("boolean",search["inputSchema"]!["properties"]!["onlyManual"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void ResourceBatchCatalogDocumentsScopeAndProductionSaveSemantics()
    {
        var tool = McpTools.BuildCatalog().Single(x => x!["name"]!.GetValue<string>() == "fetch_resources")!;
        var description = tool["description"]!.GetValue<string>();
        Assert.Contains("virtualized", description); Assert.Contains("200-song", description);
        Assert.Contains("no forced overwrite", description); Assert.Contains("save settings", description);
        Assert.Contains("same-name .lrc", description); Assert.Contains("deleted after successful write", description);
        Assert.True(tool["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(tool["annotations"]!["openWorldHint"]!.GetValue<bool>());
        var schema = tool["inputSchema"]!;
        Assert.Equal(new[] { "action", "kind", "scope", "trackIds" }, schema["properties"]!.AsObject().Select(p => p.Key));
        Assert.Equal(1000, schema["properties"]!["trackIds"]!["maxItems"]!.GetValue<int>());
    }
    [Fact]
    public void OutputCatalogDescribesOpaqueEndpointsWithoutChangingInputs()
    {
        var catalog = McpTools.BuildCatalog();
        var read = catalog.Single(x => x!["name"]!.GetValue<string>() == "get_output")!;
        Assert.Contains("opaque", read["description"]!.GetValue<string>());
        Assert.Empty(read["inputSchema"]!["properties"]!.AsObject());
        var write = catalog.Single(x => x!["name"]!.GetValue<string>() == "set_output")!;
        var fields = write["inputSchema"]!["properties"]!.AsObject();
        Assert.Equal(new[] { "automaticFormat", "device", "exclusive" }, fields.Select(x => x.Key).Order().ToArray());
        Assert.Contains("opaque", fields["device"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public void PlaybackCatalogPreservesActionsAndShortcutSemantics()
    {
        var tool = McpTools.BuildCatalog().Single(t => t!["name"]!.GetValue<string>() == "playback")!;
        var description = tool["description"]!.GetValue<string>();
        Assert.Contains("same PlayPause service", description);
        Assert.Contains("start playback even when paused", description);
        var properties = tool["inputSchema"]!["properties"]!.AsObject();
        Assert.Equal(new[] { "action", "seconds" }, properties.Select(p => p.Key));
        var action = properties["action"]!;
        Assert.Equal(new[] { "resume", "pause", "toggle", "next", "previous", "seek" },
            action["enum"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("Space semantics", action["description"]!.GetValue<string>());
        Assert.Contains("hardware-volume confirmation", action["description"]!.GetValue<string>());
    }

    [Fact]
    public void DiagnosticsDescribeProductionTagWritingPolicy()
    {
        var tool = McpTools.BuildCatalog().Single(x => x!["name"]!.GetValue<string>() == "get_diagnostics")!;
        Assert.Contains("tagWriting", tool["description"]!.GetValue<string>());
        Assert.Empty(tool["inputSchema"]!["properties"]!.AsObject());
    }
    static McpSession Session(Func<string, JsonObject, Task<JsonObject>>? call = null) =>
        new(McpTools.BuildCatalog(), call ?? ((_, _) => Task.FromResult(new JsonObject { ["ok"] = true })));

    static async Task Ready(McpSession session, string version = McpSession.ProtocolVersion)
    {
        var result = await session.HandleAsync("""{"jsonrpc":"2.0","id":"init","method":"initialize","params":{"protocolVersion":"VERSION","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""".Replace("VERSION", version));
        Assert.Equal(version == "future" ? McpSession.ProtocolVersion : version, result!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("init", result["id"]!.GetValue<string>());
        Assert.Null(await session.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2025-06-18")]
    [InlineData("2025-03-26")]
    [InlineData("2024-11-05")]
    [InlineData("future")]
    public async Task NegotiatesVersionsAndReturnsDiscoverableTools(string version)
    {
        var session = Session();
        await Ready(session, version);
        var response = await session.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = response!["result"]!["tools"]!.AsArray();
        Assert.Equal(59, tools.Count);
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "folder_cover");
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "get_appearance");
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "set_appearance");
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "sync_mesh");
        Assert.DoesNotContain(tools, tool => tool!["name"]!.GetValue<string>() == "sync_groups");
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "settings_window");
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "capture_window");
        Assert.Equal(tools.Count, tools.Select(t => t!["name"]!.GetValue<string>()).Distinct().Count());
        Assert.All(tools, t => Assert.False(t!["inputSchema"]!["additionalProperties"]!.GetValue<bool>()));
        var update = Assert.Single(tools, tool => tool!["name"]!.GetValue<string>() == "check_update")!;
        Assert.Empty(update["inputSchema"]!["properties"]!.AsObject());
        Assert.True(update["annotations"]!["openWorldHint"]!.GetValue<bool>());
        var mobile = Assert.Single(tools, tool => tool!["name"]!.GetValue<string>() == "get_mobile_download")!;
        Assert.True(mobile["inputSchema"]!["properties"]!.AsObject().ContainsKey("probe"));
        Assert.True(mobile["inputSchema"]!["properties"]!.AsObject().ContainsKey("sync"));
        Assert.False(mobile["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(mobile["annotations"]!["openWorldHint"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("{", -32700)]
    [InlineData("[]", -32600)]
    [InlineData("null", -32600)]
    [InlineData("{}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":{},\"method\":\"ping\"}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":[]}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}", -32602)]
    public async Task RejectsMalformedRequests(string request, int code)
    {
        var response = await Session().HandleAsync(request);
        Assert.Equal(code, response!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task EnforcesLifecycleAndDoesNotExecuteNotifications()
    {
        var called = 0;
        var session = Session((_, _) => { called++; return Task.FromResult(new JsonObject()); });
        var early = await session.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_status"}}""");
        Assert.Equal(-32600, early!["error"]!["code"]!.GetValue<int>());
        await Ready(session);
        Assert.Null(await session.HandleAsync("""{"jsonrpc":"2.0","method":"tools/call","params":{"name":"get_status"}}"""));
        Assert.Equal(0, called);
        var response = await session.HandleAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_status"}}""");
        Assert.Equal(1, called);
        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(response["result"]!["structuredContent"]!.ToJsonString(), response["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("song_columns", "{\"action\":\"set\",\"tag\":\"Tags\",\"visible\":true}")]
    [InlineData("song_columns", "{\"action\":\"set\",\"tag\":\"Mood\",\"order\":11}")]
    [InlineData("search_tracks", "{\"onlyManual\":\"true\"}")]
    [InlineData("explain_analysis", "{\"trackId\":1,\"sensitivity\":\"STRICT\"}")]
    [InlineData("analyze_tracks", "{\"action\":\"start\",\"trackIds\":[1],\"sensitivity\":\"NORMAL\"}")]
    [InlineData("preference_data", "{\"action\":\"create\"}")]
    [InlineData("preference_data", "{\"action\":\"status\",\"profileId\":\"old\"}")]
    [InlineData("set_volume", "{\"volume\":101}")]
    [InlineData("fetch_resources", "{}")]
    [InlineData("fetch_resources", "{\"action\":\"force\"}")]
    [InlineData("fetch_resources", "{\"action\":\"start\",\"kind\":\"both\"}")]
    [InlineData("fetch_resources", "{\"action\":\"start\",\"scope\":\"library\"}")]
    [InlineData("fetch_resources", "{\"action\":\"start\",\"trackIds\":[]}")]
    [InlineData("fetch_resources", "{\"action\":\"start\",\"force\":true}")]
    [InlineData("set_output", "{\"sampleRateMode\":\"invalid\"}")]
    [InlineData("set_output", "{\"sampleRateMode\":\"auto\"}")]
    [InlineData("set_output", "{\"automaticFormat\":\"true\"}")]
    [InlineData("set_output", "{\"sampleRate\":0}")]
    [InlineData("set_output", "{\"sampleRate\":44100.5}")]
    [InlineData("set_output", "{\"sampleRate\":1536001}")]
    [InlineData("set_volume", "{\"muted\":\"true\"}")]
    [InlineData("get_status", "{\"unknown\":true}")]
    [InlineData("search_tracks", "{\"offset\":-1}")]
    [InlineData("search_tracks", "{\"limit\":201}")]
    [InlineData("search_tracks", "{\"limit\":1.5}")]
    [InlineData("search_tracks", "{\"sort\":\"bad\"}")]
    [InlineData("search_tracks", "{\"reverse\":\"true\"}")]
    [InlineData("edit_file_tags", "{\"trackId\":1}")]
    [InlineData("edit_file_tags", "{\"trackId\":-1,\"title\":\"test\"}")]
    [InlineData("edit_file_tags", "{\"trackId\":1,\"year\":99}")]
    [InlineData("edit_file_tags", "{\"trackId\":1,\"trackNo\":65536}")]
    [InlineData("edit_file_tags", "{\"trackId\":1,\"genre\":null}")]
    [InlineData("get_track", "{}")]
    [InlineData("get_track", "{\"trackId\":null}")]
    [InlineData("set_smart_tags", "{\"trackIds\":[],\"mood\":\"SPORT\"}")]
    [InlineData("set_smart_tags", "{\"trackIds\":[1]}")]
    [InlineData("set_smart_tags", "{\"trackIds\":[1],\"mood\":\"VOCAL\"}")]
    [InlineData("set_smart_tags", "{\"trackIds\":[1],\"voice\":null}")]
    [InlineData("set_smart_tags", "{\"trackIds\":[1],\"genre\":\"POP\"}")]
    [InlineData("set_smart_tags", "{\"trackIds\":[1],\"extra\":true}")]
    [InlineData("play_tracks", "{\"trackIds\":[]}")]
    [InlineData("play_tracks", "{\"trackIds\":[\"1\"]}")]
    [InlineData("playback", "{\"action\":\"stop_typo\"}")]
    [InlineData("edit_playlist", "{\"action\":\"create\",\"name\":\"   \"}")]
    [InlineData("settings_window", "{\"action\":\"invalid\"}")]
    [InlineData("settings_window", "{\"action\":\"open\",\"scrollY\":-1}")]
    [InlineData("capture_window", "{\"target\":\"popup\"}")]
    [InlineData("capture_window", "{\"scale\":0.1}")]
    [InlineData("capture_window", "{\"scale\":4.0}")]
    [InlineData("capture_window", "{\"unknown\":true}")]
    public async Task InvalidToolArgumentsProduceToolErrorsWithoutCallingServices(string name, string arguments)
    {
        var session = Session((_, _) => throw new Exception("Must not call services"));
        await Ready(session);
        var response = await session.HandleAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"NAME","arguments":ARGS}}""".Replace("NAME", name).Replace("ARGS", arguments));
        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("Modified", false)]
    [InlineData("FileName", true)]
    public async Task SearchSortOverridesPassSchemaWithoutChangingTheToolContract(string sort, bool reverse)
    {
        JsonObject? received = null;
        var session = Session((_, args) => { received = args; return Task.FromResult(new JsonObject()); });
        await Ready(session);
        var response = await session.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "search_tracks", ["arguments"] = new JsonObject { ["sort"] = sort, ["reverse"] = reverse } }
        }.ToJsonString());
        Assert.False(response!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(sort, received!["sort"]!.GetValue<string>());
        Assert.Equal(reverse, received["reverse"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UnknownMethodsToolsAndServiceFailuresHaveDistinctErrorsAndSessionSurvives()
    {
        var session = Session((_, _) => throw new ArgumentException("Track unavailable"));
        await Ready(session);
        var method = await session.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"no_such_method"}""");
        Assert.Equal(-32601, method!["error"]!["code"]!.GetValue<int>());
        var tool = await session.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"no_such_tool"}}""");
        Assert.Equal(-32602, tool!["error"]!["code"]!.GetValue<int>());
        var failure = await session.HandleAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_status"}}""");
        Assert.True(failure!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("Track unavailable", failure["result"]!["content"]![0]!["text"]!.GetValue<string>());
        var ping = await session.HandleAsync("""{"jsonrpc":"2.0","id":4,"method":"ping"}""");
        Assert.NotNull(ping!["result"]);
    }

    [Fact]
    public async Task FramingAcceptsCrLfUnicodeAndMultipleMessagesButDiscardsTruncatedFinalMessage()
    {
        using var reader = new StringReader("你好\r\n" + new string('a', 9000) + "\nunfinished");
        var lines = new List<string>();
        await foreach (var line in McpWire.ReadLinesAsync(reader)) lines.Add(line);
        Assert.Equal(new[] { "你好", new string('a', 9000) }, lines);
    }

    [Fact]
    public async Task FramingBoundsMemoryEvenWithoutNewline()
    {
        using var reader = new StringReader(new string('x', McpWire.MaxMessageLength + 1));
        await Assert.ThrowsAsync<IOException>(async () => { await foreach (var _ in McpWire.ReadLinesAsync(reader)) { } });
    }
}

[Collection("Avalonia UI")]
public sealed class McpWindowCaptureTests
{
    static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task SettingsWindowAndCaptureWindowRenderValidPngsAndEnforcePathAndSectionValidation()
    {
        using var session = Avalonia.Headless.HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(() =>
        {
            using var h = new PlayingVisibilityTests.Harness();
            var mainPng = Path.Combine(Path.GetTempPath(), $"jeek-test-main-{Guid.NewGuid():N}.png");
            var settingsPng = Path.Combine(Path.GetTempPath(), $"jeek-test-settings-{Guid.NewGuid():N}.png");
            string? autoPng = null;
            try
            {
                // Capture main window directly without touching mouse/keyboard.
                var mainCapture = h.Tools.Call("capture_window", new JsonObject { ["target"] = "main", ["path"] = mainPng, ["scale"] = 1.0 });
                Assert.True(mainCapture["captured"]!.GetValue<bool>());
                Assert.Equal("main", mainCapture["target"]!.GetValue<string>());
                Assert.True(mainCapture["width"]!.GetValue<int>() >= 100);
                Assert.True(mainCapture["height"]!.GetValue<int>() >= 100);
                Assert.Equal(PngHeader, File.ReadAllBytes(mainPng)[..8]);

                // Reject settings-only options on target=main.
                Assert.Throws<ArgumentException>(() => h.Tools.Call("capture_window", new JsonObject { ["target"] = "main", ["section"] = "播放" }));

                // Inspect available sections and reject unknown sections.
                var status = h.Tools.Call("settings_window", new JsonObject { ["action"] = "status" });
                Assert.False(status["open"]!.GetValue<bool>());
                var sections = status["sections"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
                Assert.NotEmpty(sections);
                Assert.Throws<ArgumentException>(() => h.Tools.Call("settings_window", new JsonObject { ["action"] = "open", ["section"] = "no-such-section" }));

                // Reject paths outside temp/data (including prefix-sibling bypass) and non-png extensions.
                var siblingBypass = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + "-evil\\escape.png";
                Assert.Throws<ArgumentException>(() => h.Tools.Call("capture_window", new JsonObject { ["target"] = "main", ["path"] = siblingBypass }));
                Assert.Throws<ArgumentException>(() => h.Tools.Call("capture_window", new JsonObject { ["target"] = "main", ["path"] = Path.Combine(Path.GetTempPath(), "not-png.jpg") }));

                // Auto-open settings window without activation, capture specific section + scrollY, then close via closeAfter.
                var targetSection = sections[0];
                var settingsCapture = h.Tools.Call("capture_window", new JsonObject
                {
                    ["target"] = "settings",
                    ["section"] = targetSection,
                    ["scrollY"] = 40.0,
                    ["path"] = settingsPng,
                    ["closeAfter"] = true
                });
                Assert.True(settingsCapture["captured"]!.GetValue<bool>());
                Assert.Equal("settings", settingsCapture["target"]!.GetValue<string>());
                Assert.Equal(targetSection, settingsCapture["selectedSection"]!.GetValue<string>());
                Assert.Equal(PngHeader, File.ReadAllBytes(settingsPng)[..8]);
                Assert.False(h.Tools.Call("settings_window", new JsonObject { ["action"] = "status" })["open"]!.GetValue<bool>());

                // Omitted path generates a valid PNG in system temp directory.
                var autoResult = h.Tools.Call("capture_window", new JsonObject { ["target"] = "main" });
                autoPng = autoResult["path"]!.GetValue<string>();
                Assert.True(File.Exists(autoPng));
                Assert.Equal(PngHeader, File.ReadAllBytes(autoPng)[..8]);

                h.Pump();
            }
            finally
            {
                if (File.Exists(mainPng)) File.Delete(mainPng);
                if (File.Exists(settingsPng)) File.Delete(settingsPng);
                if (autoPng is not null && File.Exists(autoPng)) File.Delete(autoPng);
            }
        }, default);
    }
}
