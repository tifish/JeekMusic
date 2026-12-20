using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using JeekMusic.Library;
using JeekMusic.Playback;
using JeekMusic.Settings;
using JeekMusic.Sync;
using JeekTools.Sync;

namespace JeekMusic.App.Tests;

[Collection("Avalonia UI")]
public sealed class LanPairingConfirmationTests
{
    static async Task<JsonObject> SendSingleFrameAsync(int port, string pin, JsonObject payload)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => TlsPinning.MatchesFingerprint(cert, pin));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        });

        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await ssl.WriteAsync(header);
        await ssl.WriteAsync(bytes);
        await ssl.FlushAsync();

        await ssl.ReadExactlyAsync(header);
        var len = BinaryPrimitives.ReadInt32BigEndian(header);
        var replyBytes = new byte[len];
        await ssl.ReadExactlyAsync(replyBytes);
        return JsonNode.Parse(Encoding.UTF8.GetString(replyBytes))!.AsObject();
    }

    [Fact]
    public async Task Lan3ChoiceConfirmationPairing_WorksEndToEndOverPinnedTls()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(LayoutRenderingApplication));
        await session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "JeekMusicLanPair_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var configPath = Path.Combine(root, "lan-sync.json");
                File.WriteAllText(configPath, """{"enabled":true,"bindAddress":"127.0.0.1"}""");

                using var app = new AppServices(
                    new SettingsStore(Path.Combine(root, "settings.json")),
                    new LibraryDb(":memory:"),
                    source => new PlayerService(source, o => new OutputModeSwitchTests.FakeEngine(o), new OutputModeSwitchTests.FakeEndpointVolume()),
                    owner => new LanSyncService(owner, null, configPath, false));

                await app.LanSync.StartAsync(0);
                var port = app.LanSync.Port;
                var pin = app.LanSync.Fingerprint;
                Assert.True(port > 0);
                Assert.True(MeshTrust.IsValidHex64(pin));

                // 1. Start pairing request over pinned TLS
                var phoneId = MeshTrust.GenerateIdHex();
                var start1 = await SendSingleFrameAsync(port, pin, new JsonObject
                {
                    ["op"] = "lan_pair_request",
                    ["deviceId"] = phoneId,
                    ["name"] = "Pixel 9",
                    ["platform"] = "android",
                });
                var sessionId1 = start1["sessionId"]!.GetValue<string>();
                var pollSecret1 = start1["pollSecret"]!.GetValue<string>();
                var code1 = start1["code"]!.GetValue<string>();
                Assert.Equal(2, code1.Length);

                var pending1 = app.LanSync.LanPairing.GetActivePendingSession();
                Assert.NotNull(pending1);
                Assert.Equal(3, pending1!.Choices.Count);
                Assert.Contains(code1, pending1.Choices);

                // 2. Picking a decoy rejects immediately (single-shot)
                var decoy = pending1.Choices.First(c => c != code1);
                var wrongDecision = app.LanSync.LanPairing.SelectChoice(sessionId1, decoy);
                Assert.False(wrongDecision.Approved);
                Assert.Equal("wrong_code", wrongDecision.Reason);

                var statusRejected = await SendSingleFrameAsync(port, pin, new JsonObject
                {
                    ["op"] = "lan_pair_status",
                    ["sessionId"] = sessionId1,
                    ["pollSecret"] = pollSecret1,
                });
                Assert.Equal("rejected", statusRejected["status"]!.GetValue<string>());
                Assert.Equal("wrong_code", statusRejected["reason"]!.GetValue<string>());

                // 3. New session: picking right choice approves and issues token + mesh bundle
                var start2 = await SendSingleFrameAsync(port, pin, new JsonObject
                {
                    ["op"] = "lan_pair_request",
                    ["deviceId"] = phoneId,
                    ["name"] = "Pixel 9",
                    ["platform"] = "android",
                });
                var sessionId2 = start2["sessionId"]!.GetValue<string>();
                var pollSecret2 = start2["pollSecret"]!.GetValue<string>();
                var code2 = start2["code"]!.GetValue<string>();

                var approved = app.LanSync.LanPairing.SelectChoice(sessionId2, code2);
                Assert.True(approved.Approved);

                var statusApproved = await SendSingleFrameAsync(port, pin, new JsonObject
                {
                    ["op"] = "lan_pair_status",
                    ["sessionId"] = sessionId2,
                    ["pollSecret"] = pollSecret2,
                });
                Assert.Equal("approved", statusApproved["status"]!.GetValue<string>());
                var pairing = statusApproved["pairing"]!.AsObject();
                var issuedToken = pairing["token"]!.GetValue<string>();
                Assert.True(MeshTrust.IsValidHex64(issuedToken));
                Assert.Equal(4, pairing["protocol"]!.GetValue<int>());
                Assert.Equal(pin, pairing["pin"]!.GetValue<string>());

                // 4. Second poll cannot re-claim token
                var secondClaim = await SendSingleFrameAsync(port, pin, new JsonObject
                {
                    ["op"] = "lan_pair_status",
                    ["sessionId"] = sessionId2,
                    ["pollSecret"] = pollSecret2,
                });
                Assert.Equal("not_found", secondClaim["code"]!.GetValue<string>());

                // 5. Issued token actually authenticates a LanPeerClient capabilities call
                await using var peer = new LanPeerClient(new JsonObject
                {
                    ["host"] = "127.0.0.1",
                    ["port"] = port,
                    ["pin"] = pin,
                    ["deviceId"] = phoneId,
                    ["token"] = issuedToken,
                });
                var caps = await peer.Call("capabilities");
                Assert.Equal(4, caps["protocol"]!.GetValue<int>());
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }, CancellationToken.None);
    }
}
