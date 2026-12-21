using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using JeekMusic.Core.Sync;
using JeekTools.Sync;

namespace JeekMusic.Sync;

/// <summary>
/// LAN-only 2-digit 3-choice confirmation pairing backed by the shared
/// <see cref="LanPairingManager{TDevice,TPayload}"/> from <c>JeekTools.Sync</c>.
/// </summary>
public sealed partial class LanSyncService
{
    LanPairingManager<string, JsonObject>? _lanPairing;

    public LanPairingManager<string, JsonObject> LanPairing =>
        _lanPairing ??= new LanPairingManager<string, JsonObject>(AuthorizeLanDevice);

    LanPairAuthorization<string, JsonObject> AuthorizeLanDevice(LanPairingSessionSnapshot session)
    {
        var id = session.RequestedDeviceId;
        if (string.IsNullOrEmpty(id) || id.Length is < 16 or > 64 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            id = MeshTrust.GenerateIdHex();
        var name = session.DeviceName;
        var platform = string.IsNullOrWhiteSpace(session.Platform) ? "android" : session.Platform;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        JsonArray lanEndpoints;
        JsonObject? externalEndpoint;
        lock (_gate)
        {
            if (Devices[id] is null && Devices.Count >= 64)
                throw Busy();
            Invalidate(id);
            Devices[id] = new JsonObject
            {
                ["name"] = name,
                ["tokenHash"] = Hash(token),
                ["generation"] = Stamp(),
                ["permissions"] = LanPairingPolicy.Permissions(),
                ["permissionMigration"] = LanPairingPolicy.Mode,
                ["source"] = "paired",
            };
            Save();
            Notify();
            (lanEndpoints, externalEndpoint) = BuildAdvertisedEndpointsLocked();
        }

        _app.GroupSync.ClearRevocation(id);
        _app.GroupSync.OnPeerAuthenticatedInbound(id, name, platform, "", "", defaultSyncEnabled: true, source: "paired");
        var bundle = _app.GroupSync.BuildMeshPairingBundle(includeKey: true);
        var payload = new JsonObject
        {
            ["token"] = token,
            ["protocol"] = 4,
            ["deviceId"] = _app.GroupSync.LocalDeviceId,
            ["pin"] = Fingerprint,
            ["name"] = _app.GroupSync.LocalDeviceName,
            ["lanEndpoints"] = lanEndpoints,
            ["externalEndpoint"] = externalEndpoint,
            ["meshId"] = bundle["meshId"]?.DeepClone(),
            ["meshKey"] = bundle["meshKey"]?.DeepClone(),
            ["meshDirectory"] = bundle["meshDirectory"]?.DeepClone(),
            ["meshRevoked"] = bundle["meshRevoked"]?.DeepClone(),
            ["meshFolderCatalog"] = bundle["meshFolderCatalog"]?.DeepClone(),
        };

        return new LanPairAuthorization<string, JsonObject>(id, id, name, payload);
    }

    async Task<JsonObject> DispatchLanPairAsync(JsonObject a, IPAddress clientIp, CancellationToken cancel)
    {
        var op = a["op"]?.GetValue<string>();
        if (op == "lan_pair_request")
        {
            var deviceName = a["name"]?.GetValue<string>() ?? "Android";
            var deviceId = a["deviceId"]?.GetValue<string>();
            var platform = a["platform"]?.GetValue<string>() ?? "android";
            var role = a["role"]?.GetValue<string>() ?? "phone";
            var outcome = LanPairing.StartSession(deviceName, deviceId, platform, role, clientIp.ToString());
            if (outcome.Session is null || outcome.PollSecret is null)
            {
                var code = outcome.ErrorStatusCode == 409 ? "pairing_in_progress" : "rate_limited";
                return Error(code);
            }

            return new JsonObject
            {
                ["sessionId"] = outcome.Session.SessionId,
                ["pollSecret"] = outcome.PollSecret,
                ["code"] = outcome.Session.Code,
                ["name"] = Environment.MachineName,
                ["expiresAt"] = outcome.Session.ExpiresAt.ToUnixTimeMilliseconds(),
            };
        }

        if (op == "lan_pair_status")
        {
            var sessionId = a["sessionId"]?.GetValue<string>() ?? "";
            var pollSecret = a["pollSecret"]?.GetValue<string>() ?? "";
            var poll = await LanPairing.WaitStatusAsync(sessionId, pollSecret, TimeSpan.FromSeconds(3), cancel);
            if (poll is null)
                return Error("not_found");

            var response = new JsonObject
            {
                ["status"] = poll.Status,
                ["expiresAt"] = poll.ExpiresAt.ToUnixTimeMilliseconds(),
            };
            if (!string.IsNullOrEmpty(poll.Reason))
                response["reason"] = poll.Reason;
            if (poll.Payload is not null)
                response["pairing"] = poll.Payload.DeepClone();
            return response;
        }

        if (op == "lan_pair_cancel")
        {
            var sessionId = a["sessionId"]?.GetValue<string>() ?? "";
            var pollSecret = a["pollSecret"]?.GetValue<string>() ?? "";
            var cancelled = LanPairing.Cancel(sessionId, pollSecret);
            return new JsonObject { ["cancelled"] = cancelled };
        }

        throw new ArgumentException("Unknown LAN pairing op");
    }
}
