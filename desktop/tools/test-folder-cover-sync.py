"""Check folder cover exchange against a real isolated Windows MCP and TLS service."""
import argparse
import base64
import hashlib
import importlib
import json
from pathlib import Path
import shutil
import tempfile
from urllib.parse import urlsplit
import uuid
import wave

from mcp_client import DEFAULT_EXE, McpClient

startup = importlib.import_module("test-mcp")
lan = importlib.import_module("test-lan-sync")
pictures = Path(lan.__file__).resolve().parents[2] / "testdata" / "tag-writing"


def verify(exe, root):
    data, music = root / "data", root / "music"
    data.mkdir()
    (data / "settings.json").write_text(json.dumps({
        "closeAction": "Exit", "autoUpdateCheck": False, "analysisMode": "Manual",
        "onlineLyrics": False, "onlineCovers": False,
    }), encoding="utf-8")
    for i, folder in enumerate(("East/Twin", "West/Twin", "Empty")):
        song = music / folder / "test.wav"
        song.parent.mkdir(parents=True)
        with wave.open(str(song), "wb") as audio:
            audio.setparams((1, 2, 8000, 0, "NONE", "silent"))
            audio.writeframes(bytes([i, 0]) * 40000)
        if folder != "Empty":
            shutil.copyfile(pictures / "front.jpg", song.with_suffix(".jpg"))

    with McpClient(exe, data) as client:
        def call(name, **args):
            return startup.call(client, name, **args)

        diag = call("get_diagnostics")
        assert Path(diag["processPath"]).resolve() == exe.resolve()
        session = None
        try:
            call("lan_sync_control", action="start", port=0)
            call("add_folder", path=str(music))
            songs = startup.wait_for(client, "search_tracks", lambda r: r["total"] == 3)["items"]
            folder_id = songs[0]["folderId"]
            west = next(s for s in songs if s["dir"] == "West\\Twin\\")
            call("lan_sync_control", action="share", folderId=folder_id)
            invitation = urlsplit(call("lan_sync_control", action="invite", host="10.0.2.2")["invitation"])
            pin, secret = invitation.path.strip("/").split("/")
            conn = dict(port=invitation.port, pin=pin, deviceId=uuid.uuid4().hex)

            def wire(op, **args):
                result = session.request(op, **args)
                assert "error" not in result, result.get("error")
                return result

            conn["token"] = lan.wire(conn, "pair", invitation=secret, name="Cover fixture")["token"]
            session = importlib.import_module("test-lan-security").Wire(conn)
            assert wire("capabilities")["folderCoverProtocol"] == 1
            assert call("sync_mesh", action="status")["folderCoverProtocol"] == 1
            shared, = wire("roots")["roots"]
            collection = shared["collectionId"]

            def previews(items, cid=collection):
                return wire("mesh_folder_art", meshSyncProtocol=1, rootId=shared["rootId"],
                            collectionId=cid, items=items)

            query = [{"path": path} for path in ("", "West/Twin/", "Empty/", "Missing/")]
            result = previews(query)
            hashes = {item["path"]: item["hash"] for item in result["items"]}
            assert set(hashes) == {"", "West/Twin/", "Empty/"} and hashes["Empty/"] == ""
            assert hashes[""] == hashes["West/Twin/"] and len(result["images"]) == 1
            assert hashlib.sha256(base64.b64decode(result["images"][hashes[""]])).hexdigest() == hashes[""]
            assert not previews(result["items"])["images"]
            assert not previews(query, uuid.uuid4().hex)["items"]

            def pull(after=0, **caps):
                changes = {}
                for batch in range(200):
                    page = wire("mesh_pull", meshSyncProtocol=1, artistCoverProtocol=1,
                                afterSeq=after, refresh=batch == 0, limit=1, **caps)
                    for row in page["rows"]:
                        mutation = row["mutation"]
                        if mutation["key"].startswith("folder-cover:"):
                            changes[mutation["key"]] = mutation["payload"]
                    if not page["hasMore"]:
                        assert page["next"] == page["head"]
                        return changes, page["next"]
                    assert page["next"] > after
                    after = page["next"]
                raise AssertionError("Mesh did not finish paging")

            def cover(path, action="set", **args):
                return call("folder_cover", folderId=folder_id, dir=path, action=action, **args)

            cover("West/Twin", trackId=west["id"])
            cover("East/Twin", imagePath=str(pictures / "back.jpg"))
            rows, head = pull(folderCoverProtocol=1)
            prefix = "folder-cover:collection:" + collection + "/"
            east_key, west_key = prefix + "East/Twin/", prefix + "West/Twin/"
            assert set(rows) == {east_key, west_key}
            east_art, west_art = json.loads(rows[east_key]), json.loads(rows[west_key])
            assert east_art["track"] == "" and west_art["track"] == "test.wav"
            assert east_art["image"] != west_art["image"]
            old, cursor = pull()
            assert not old and cursor >= head
            assert not pull(folderCoverProtocol=2)[0]
            assert not pull(head, folderCoverProtocol=1)[0]
            cover("East/Twin", "reset")
            reset, end = pull(head, folderCoverProtocol=1)
            assert reset == {east_key: None}
            assert not pull(end, folderCoverProtocol=1)[0]
            assert cover("West/Twin", "status")["selectedTrackId"] == west["id"]
        finally:
            if session:
                session.close()
            startup.close_player(diag["processId"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    with tempfile.TemporaryDirectory(prefix="jeekmusic-folder-sync-") as temp:
        verify(parser.parse_args().exe, Path(temp))
    print("PASS: folder cover TLS negotiation, mapping, thumbnail cache, paged deltas and reset")
