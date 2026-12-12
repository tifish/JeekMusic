import argparse
import importlib.util
import json
from pathlib import Path
import sqlite3
import wave

from mcp_client import McpClient

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("startup_checks", Path(__file__).with_name("test-mcp.py"))
startup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(startup)


def prepare_library(description, count):
    p = argparse.ArgumentParser(description=description)
    p.add_argument("--exe", type=Path, required=True)
    p.add_argument("--data", type=Path, required=True)
    p.add_argument("--report", type=Path, required=True)
    p.add_argument("--language", choices=["zh-CN", "en"], default="zh-CN")
    p.add_argument("--keep-running", action="store_true")
    a = p.parse_args()
    data = a.data.resolve()
    assert data.is_relative_to(ROOT / "desktop/artifacts") and data.name.endswith("fixture")
    assert not data.exists(), "Use a fresh fixture; never overwrite an existing library"
    data.mkdir(parents=True)
    music = data / "music"
    music.mkdir()
    (data / "settings.json").write_text(json.dumps(dict(closeAction="Exit", autoUpdateCheck=False,
        analysisMode="Manual", onlineLyrics=False, onlineCovers=False, songSort="FileName",
        sortDescending=False, language=a.language)), encoding="utf-8")
    with McpClient(a.exe, data) as client:
        startup.close_player(startup.call(client, "get_diagnostics")["processId"])
    frame = dict(vocal=0, classical=-1, calm=0, energy=0, orchestra=0)
    evidence = dict(contract=7, feature_complete=True, additional_reasons=[], segments=[
        dict(start_ms=0, end_ms=100, sample_count=3200, mean=frame, frames=[frame])])
    scores = dict(bpm_confidence=0, loudness=-70, loudness_range=0, onset_rate=0,
        centroid_hz=0, low_ratio=0, vocal_score=0, classical_score=-1,
        calm_level=0, energy_level=0, orchestra_level=0, analysis_evidence=json.dumps(evidence))
    with sqlite3.connect(data / "library.db") as db:
        folder = str(music) + "\\"
        db.execute("INSERT INTO library_folder(id,volume_id,path_in_volume,last_root,display_name,available,added_at) VALUES(1,'path',?,?,'Annotation fixture',1,1)", (folder, folder))
        for i in range(1, count + 1):
            file = music / f"song{i:03}.wav"
            with wave.open(str(file), "wb") as w:
                w.setnchannels(1); w.setsampwidth(2); w.setframerate(8000); w.writeframes(b"\0\0" * 800)
            ticks = file.stat().st_mtime_ns // 100 + 621355968000000000
            size = file.stat().st_size
            db.execute("""INSERT INTO track(id,track_key,folder_id,dir,file_name,title,artist_display,artist_inferred,artists,
                duration_ms,has_lyrics,has_cover,mtime,size,sort_title,sort_file,sort_artist,genre)
                VALUES(?,?,1,'',?,?,'Fixture artist',0,'Fixture artist',100,0,0,?,?,?,?,'fixture','')""",
                (i, f"annotation{i}", file.name, f"Annotation {i:03}", ticks, size, f"annotation{i:03}", file.name))
            if i != 3:  # One deliberately unrecognized row alongside automatic and manual rows.
                db.execute("INSERT INTO track_features VALUES(?, ?, 7, ?, 0, 1)",
                    (f"annotation{i}", f"{ticks}:{size}", json.dumps(scores)))
    return a, data
