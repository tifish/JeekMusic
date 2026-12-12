"""Targeted real MCP regression using generated silence and an isolated library only.

No audio output, network, user labels or training. --keep-running leaves the fixture
available for the small native visual/cell-interaction acceptance step.
"""
import json
import time
from annotation_fixture import prepare_library, startup
from mcp_client import McpClient


def main():
    a, data = prepare_library(__doc__, 48)
    player = None
    leave_running = False
    report = {}
    try:
        with McpClient(a.exe, data) as c:
            call = lambda name, **args: startup.call(c, name, **args)
            diag = call("get_diagnostics"); player = diag["processId"]
            catalog = c.request("tools/list")
            a.report.with_suffix(".catalog.json").write_text(json.dumps(catalog, indent=2), encoding="utf-8")
            assert {'song_columns', 'set_smart_tags', 'explain_analysis'} <= {t["name"] for t in catalog["tools"]}
            schema = next(t for t in catalog["tools"] if t["name"] == "get_diagnostics")["inputSchema"]
            assert schema["properties"] == {} and schema["additionalProperties"] is False
            for tag in ("Artist", "Album", "Duration", "FileName", "Modified", "Format"):
                call("song_columns", action="set", tag=tag, visible=False)
            for tag in ("Mood", "Voice", "Genre", "Calmness"):
                call("song_columns", action="set", tag=tag, visible=True, width=116)
            call("show_window")

            def columns():
                return call("get_diagnostics")["mainLayout"]["smartTagColumns"]

            def settled():
                deadline = time.monotonic() + 15
                while True:
                    d = columns(); selection = d["selectionAfterCorrection"]
                    if not selection["computingRows"] and not selection["pending"]:
                        return d
                    assert time.monotonic() < deadline, d
                    time.sleep(.05)

            settled()
            initial = call("get_status")
            assert not initial["playing"] and initial["queueCount"] == 0
            assert not any(cell["manualIndicatorVisible"] for cell in columns()["realizedCells"])
            automatic = call("explain_analysis", trackId=2)["automatic"]
            assert automatic["VOICE"] == "VOCAL"
            call("set_smart_tags", trackIds=[2], mood="SPORT", voice="VOCAL", genre="CLASSICAL", calmness="CALM")
            d = settled()
            cells = [cell for cell in d["realizedCells"] if cell["trackId"] == 2]
            assert len(cells) == 4 and all(cell["manualIndicatorVisible"] for cell in cells), d
            expected_help = "Manually annotated" if a.language == "en" else "手工标注"
            assert all(cell["helpText"] == expected_help for cell in cells)
            assert d["selectionAfterCorrection"]["selectedTrackIds"] == [3]
            report["sameValueManualFourIndicatorsAndNextSelection"] = True
            call("set_smart_tags", trackIds=[2], mood="AUTO", voice="AUTO", genre="AUTO", calmness="AUTO")
            d = settled()
            assert not any(cell["manualIndicatorVisible"] for cell in d["realizedCells"] if cell["trackId"] in (2, 3))
            assert call("get_track", trackId=2)["tagSources"]["voice"] == "AUTO"
            report["autoImmediatelyRemovesMarkersAndUnknownHasNone"] = True
            # Offscreen targets exercise real DataGrid virtualization and next/tail visibility.
            for targets, expected in [([25], 26), ([48], 47), ([32, 28], 29), ([1], 2)]:
                call("set_smart_tags", trackIds=targets, voice="VOCAL")
                d = settled()
                assert d["selectionAfterCorrection"]["selectedTrackIds"] == [expected], d
                deadline = time.monotonic() + 5
                while not d["selectionAfterCorrection"]["selectedFullyVisible"]:
                    assert time.monotonic() < deadline, d
                    time.sleep(.05); d = columns()
            assert not any(cell["manualIndicatorVisible"] for cell in columns()["realizedCells"] if cell["trackId"] == 3)
            report["firstMiddleTailBatchFirstAndVirtualizedVisibility"] = True
            # A failed batch never advances selection or partially changes the valid song.
            selected = columns()["selectionAfterCorrection"]["selectedTrackIds"]
            assert c.call("set_smart_tags", dict(trackIds=[2, 99999], voice="VOCAL"))["isError"]
            assert columns()["selectionAfterCorrection"]["selectedTrackIds"] == selected
            assert call("get_track", trackId=2)["tagSources"]["voice"] == "AUTO"
            report["invalidBatchDoesNotAdvance"] = True
            final = call("get_status")
            assert not final["playing"] and final["queueCount"] == 0
            report.update(version=diag["version"], dynamicCodeSupported=diag["dynamicCodeSupported"],
                framework=diag["frameworkDescription"], processPath=diag["processPath"],
                processId=player, language=a.language, toolCount=len(catalog["tools"]), noPlayback=True)
            call("checkpoint_client")
            a.report.write_text(json.dumps(report, indent=2), encoding="utf-8")
            print(json.dumps(report))
            leave_running = a.keep_running
            if not a.keep_running:
                startup.close_player(player); player = None
    finally:
        if player and not leave_running:
            import subprocess
            subprocess.run(["taskkill", "/PID", str(player), "/F"], capture_output=True,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))


if __name__ == "__main__":
    main()
