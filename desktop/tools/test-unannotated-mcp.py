"""Unannotated filter real MCP regression using generated silence and an isolated library only.

No audio output, network, user labels or training. --keep-running leaves the fixture
available for the small native visual/cell-interaction acceptance step.
"""
import json
from annotation_fixture import prepare_library, startup
from mcp_client import McpClient


def main():
    a, data = prepare_library(__doc__, 245)
    player = None
    leave_running = False
    report = {}
    try:
        with McpClient(a.exe, data) as c:
            call=lambda name,**args: startup.call(c,name,**args)
            diag=call("get_diagnostics");player=diag["processId"]
            call("show_window")
            catalog=c.request("tools/list")
            a.report.with_suffix(".catalog.json").write_text(json.dumps(catalog,indent=2),encoding="utf-8")
            assert {'search_tracks', 'set_smart_tags', 'song_filter'} <= {t["name"] for t in catalog["tools"]}
            def wait(tool,predicate,**args):
                return startup.wait_for(c,tool,predicate,**args)
            def search(state,**args):return call("search_tracks",annotation=state,**args)
            def view(total):return wait("song_filter",lambda x:x["ready"] and x["total"]==total,action="status",limit=1)
            def selection(expected):
                return wait("get_diagnostics",lambda x:not x["mainLayout"]["smartTagColumns"]["selectionAfterCorrection"]["computingRows"] and x["mainLayout"]["smartTagColumns"]["selectionAfterCorrection"]["selectedTrackIds"]==expected)
            initial=call("get_status")
            wait("search_tracks",lambda x:x["total"]==245,annotation="unannotated",limit=1)
            assert search("manual")["total"]==0
            tail = search("unannotated", offset=200, limit=200)
            assert tail["total"] == 245 and len(tail["items"]) == 45
            # Missing model results are included too.
            assert any(x["id"]==3 for x in search("unannotated",limit=200)["items"])
            call("song_filter",action="set",annotation="unannotated",tags=[])
            view(245)
            for dimension,value in (("mood","SPORT"),("voice","VOCAL"),("genre","CLASSICAL"),("calmness","CALM")):
                call("set_smart_tags",trackIds=[220],**{dimension:value})
                wait("search_tracks",lambda x:x["total"]==244,annotation="unannotated",limit=1)
                assert search("manual")["total"]==1
                assert call("search_tracks",onlyManual=True)["items"][0]["id"]==220
                view(244);selection([221])
                call("set_smart_tags",trackIds=[220],**{dimension:"AUTO"})
                wait("search_tracks",lambda x:x["total"]==245,annotation="unannotated",limit=1)
                view(245)
            # Same automatic value must become manual, and partial AUTO is still manual.
            auto=call("explain_analysis",trackId=2)["automatic"]["VOICE"]
            assert auto=="VOCAL"
            call("set_smart_tags",trackIds=[2],voice=auto,genre="CLASSICAL")
            wait("search_tracks",lambda x:x["total"]==244,annotation="unannotated",limit=1)
            call("set_smart_tags",trackIds=[2],voice="AUTO")
            assert call("get_track",trackId=2)["tagSources"]["genre"]=="MANUAL"
            assert search("manual")["total"]==1
            call("set_smart_tags",trackIds=[2],genre="AUTO")
            wait("search_tracks",lambda x:x["total"]==245,annotation="unannotated",limit=1)
            # Full source/query/tag intersection; search never changes saved UI preference.
            all_vocal=search("all",query="Annotation",folderId=1,tags=["VOCAL"])["total"]
            assert all_vocal>200
            assert search("unannotated",query="Annotation",folderId=1,tags=["VOCAL"],offset=200)["total"]==all_vocal
            assert search("unannotated",folderId=999)["total"]==0
            assert search("unannotated",artistKey="missing")["total"]==0
            assert search("unannotated",albumKey="missing")["total"]==0
            for args in (dict(annotation="unannotated",onlyManual=True),dict(annotation="all",onlyManual=True),dict(annotation="bad"),dict(annotation="unannotated",tags=["VOCAL","INSTRUMENTAL"])):
                assert c.call("search_tracks",args).get("isError"),args
            assert c.call("song_filter",dict(action="status",annotation="manual")).get("isError")
            assert c.call("song_filter",dict(action="set")).get("isError")
            call("song_filter",action="set",annotation="manual");view(0)
            call("song_filter",action="set",annotation="unannotated");view(245)
            assert call("get_diagnostics")["songFilter"]["annotation"]=="unannotated"
            call("checkpoint_client")
            assert json.loads((data/"settings.json").read_text(encoding="utf-8-sig"))["tagFilter"]==["UNANNOTATED"]
            final=call("get_status")
            assert final["playing"]==initial["playing"] and final["queueCount"]==initial["queueCount"]
            report.update(fullLibrary245=True,fourDimensions=True,sameAutoValue=True,lastAutoWithdrawal=True,auditNotManual=True,unknownIncluded=True,sourceQueryTagPaging=True,nextSelection221=True,legacyAliasAndConflictRejection=True,persisted=True,playbackUnchanged=True,version=diag["version"],nativeAot=not diag["dynamicCodeSupported"])
            if a.keep_running:leave_running=True
        if not leave_running:
            startup.close_player(player);player=None
            with McpClient(a.exe,data) as c:
                player=startup.call(c,"get_diagnostics")["processId"]
                saved=startup.wait_for(c,"song_filter",lambda x:x["ready"] and x["total"]==245,action="status")
                assert saved["annotation"]=="unannotated"
                report["restartPersistence"]=True
    finally:
        if player and not leave_running:startup.close_player(player)
        report["processId"]=player
        a.report.write_text(json.dumps(report,indent=2),encoding="utf-8")
    print(json.dumps(report))

if __name__=="__main__":main()
