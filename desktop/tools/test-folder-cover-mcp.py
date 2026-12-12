"""Exercise production folder artwork on an isolated library of silent local WAV files."""
import argparse
from importlib import util
import json
from pathlib import Path
import shutil
import tempfile
import wave

from mcp_client import DEFAULT_EXE, McpClient

spec = util.spec_from_file_location("startup_checks", Path(__file__).with_name("test-mcp.py"))
startup = util.module_from_spec(spec)
spec.loader.exec_module(startup)
pictures = Path(__file__).resolve().parents[2] / "testdata" / "tag-writing"


def verify(exe, root):
    data, music = root / "data", root / "music"
    data.mkdir()
    (data / "settings.json").write_text(json.dumps({
        "closeAction": "Exit", "autoUpdateCheck": False, "analysisMode": "Manual",
        "onlineLyrics": False, "onlineCovers": False,
    }), encoding="utf-8")
    for name, picture in [("00", None), ("01", "front"), ("A/02", "back"), ("AB/03", None)]:
        song = music / (name + ".wav")
        song.parent.mkdir(parents=True, exist_ok=True)
        with wave.open(str(song), "wb") as audio:
            audio.setparams((1, 2, 8000, 0, "NONE", "silent"))
            audio.writeframes(bytes(8000 * 2 * 5))
        if picture:
            shutil.copyfile(pictures / (picture + ".jpg"), song.with_suffix(".jpg"))
    before = {song: song.read_bytes() for song in music.rglob("*.wav")}
    local = root / "art.jpg"
    shutil.copyfile(pictures / "back.jpg", local)
    for restart in (False, True):
        with McpClient(exe, data) as client:
            pid = startup.call(client, "get_diagnostics")["processId"]
            try:
                if not restart:
                    tools = client.request("tools/list")["tools"]
                    tool = next(t for t in tools if t["name"] == "folder_cover")
                    assert "folderCoverProtocol=1" in tool["description"]
                    assert startup.call(client, "sync_mesh", action="status")["folderCoverProtocol"] == 1
                    schema = tool["inputSchema"]
                    assert not schema["additionalProperties"] and set(schema["required"]) == {"action", "folderId"}
                    startup.call(client, "add_folder", path=str(music))
                result = startup.wait_for(client, "search_tracks", lambda r: r["total"] == 4)
                songs = {s["fileName"]: s for s in result["items"]}
                folder = songs["01.wav"]["folderId"]
                first, second = songs["01.wav"]["id"], songs["02.wav"]["id"]
                assert songs["02.wav"]["dir"] == "A\\"

                def cover(action="status", **args):
                    return startup.call(client, "folder_cover", action=action, folderId=folder, **args)

                if not restart:
                    assert cover()["folderCoverProtocol"] == 1 and not cover()["waitingForTrack"]
                    assert cover()["automatic"] and cover()["effectiveTrackId"] == first
                    assert cover(dir="A/")["effectiveTrackId"] == second
                    assert not cover(dir="AB")["hasCover"]
                    assert cover("set", trackId=second)["selectedTrackId"] == second
                    assert cover("set", dir="AB", imagePath=str(local))["mode"] == "image"
                    local.unlink()
                    for args in (dict(action="reset", trackId=first), dict(action="status", imagePath=str(local)),
                                 dict(action="set"), dict(action="set", dir="A", trackId=first),
                                 dict(action="set", trackId=songs["00.wav"]["id"]),
                                 dict(action="set", trackId=first, imagePath=str(local)),
                                 dict(action="set", imagePath="relative.jpg"), dict(action="status", dir="..")):
                        assert client.call("folder_cover", {"folderId": folder, **args})["isError"], args
                else:
                    assert cover()["effectiveTrackId"] == second and cover()["mode"] == "track"
                    assert cover(dir="AB")["mode"] == "image" and cover(dir="AB")["hasCover"]
                    assert cover("reset")["effectiveTrackId"] == first
                    assert not cover("reset", dir="AB")["hasCover"]
            finally:
                startup.close_player(pid)
    assert all(song.read_bytes() == original for song, original in before.items())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=DEFAULT_EXE)
    with tempfile.TemporaryDirectory(prefix="jeekmusic-folder-cover-") as temp:
        verify(parser.parse_args().exe, Path(temp))
    print("PASS: folder cover schema, fallback, descendants, local images, restart, reset, invalid requests, unchanged audio")
