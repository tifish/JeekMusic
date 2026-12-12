"""Real production TLS and optional Android reconciler, synthetic loopback fixture only."""
import argparse, base64, contextlib, hashlib, json, os, re, sqlite3, subprocess, sys, tempfile, time, uuid, wave
from pathlib import Path
from urllib.parse import urlsplit
import importlib.util
_spec=importlib.util.spec_from_file_location("lan_security",Path(__file__).with_name("test-lan-security.py"));_module=importlib.util.module_from_spec(_spec);_spec.loader.exec_module(_module)
Wire,call,wait=_module.Wire,_module.call,_module.wait
from mcp_client import McpClient

def main():
    parser=argparse.ArgumentParser();parser.add_argument('--exe',type=Path,required=True);parser.add_argument('--android');parser.add_argument('--public-saf',action='store_true');parser.add_argument('--auto',action='store_true');parser.add_argument('--benchmark',action='store_true');parser.add_argument('--case');parser.add_argument('--ui',type=Path);a=parser.parse_args()
    if a.android and not a.auto and not a.case:
        # Each case owns an isolated PC/credential. Sharing a server accumulates
        # scopes and synthetic short TLS sessions beyond production limits.
        cases=re.findall(r'@Test fun (\w+)\(',Path('mobile/app/src/androidTest/kotlin/com/tinyfish/jeekmusic/data/sync/LanFileSynchronizerTest.kt').read_text(encoding='utf-8'))
        assert cases
        for index,case in enumerate(cases):
            command=[sys.executable,str(Path(__file__).resolve()),'--exe',str(a.exe.resolve()),'--android',a.android,'--case',case]
            if a.public_saf:command+=['--public-saf']
            if not index and a.benchmark:command+=['--benchmark']
            if not index and a.ui:command+=['--ui',str(a.ui)]
            print('CASE '+case,flush=True);subprocess.run(command,check=True)
        print(f'PASS all {len(cases)} isolated Android reconciler cases',flush=True)
        return
    phone_id=None
    if a.android:
        assert a.android.startswith('emulator-'), 'Android regression requires an explicit emulator'
    if a.android and a.auto:
        # Manual sync includes user data, whose identity must match the paired client.
        # Inspect a stopped, initialized synthetic debug DB read-only; never log it.
        phone_adb=[str(Path(os.environ.get('ANDROID_HOME','C:/Android/sdk'))/'platform-tools/adb.exe'),'-s',a.android]
        subprocess.run(phone_adb+['shell','am','force-stop','com.tinyfish.jeekmusic.debug'],check=True,capture_output=True)
        with tempfile.TemporaryDirectory(prefix='jeek-auto-identity-') as identity:
            for name in ('jeek.db','jeek.db-wal'):
                copied=subprocess.run(phone_adb+['exec-out','run-as','com.tinyfish.jeekmusic.debug','cat','databases/'+name],capture_output=True)
                if copied.returncode==0:Path(identity,name).write_bytes(copied.stdout)
                elif name=='jeek.db':raise AssertionError('Initialized synthetic debug database required')
            with contextlib.closing(sqlite3.connect(Path(identity,'jeek.db').as_uri()+'?mode=ro',uri=True)) as database:
                phone_id=json.loads(database.execute('SELECT content FROM sync_journal WHERE id=1').fetchone()[0])['id']
            assert str(uuid.UUID(phone_id))==phone_id
    with tempfile.TemporaryDirectory(prefix='jeek-files-') as temp:
        work=Path(temp);data=work/'data';data.mkdir();music=work/'Music';music.mkdir()
        (data/'settings.json').write_text(json.dumps(dict(closeAction='Exit',autoUpdateCheck=False,analysisMode='Manual',language='en')))
        if a.case == 'backgroundMetadataImportsLanguagesWithoutFileChanges':
            (music/'LanguageMetadata').mkdir()
            with wave.open(str(music/'LanguageMetadata/language-cache.wav'),'wb') as output:
                output.setparams((1,2,16000,0,'NONE','not compressed'));output.writeframes(bytes(64000))
        (data/'lan-sync.json').write_text(json.dumps(dict(bindAddress='127.0.0.1',enabled=False,roots={},devices={})))
        with McpClient(a.exe,data=data,timeout=60) as c:
            pid=call(c,'get_diagnostics')['processId']
            try:
                call(c,'add_folder',path=str(music));call(c,'lan_sync_control',action='start',port=0)
                status=wait(lambda:(lambda s:s if s['roots'] else None)(call(c,'lan_sync_status')))
                port=status['port'];root=status['roots'][0]['rootId']
                u=urlsplit(call(c,'lan_sync_control',action='invite',host='127.0.0.1')['invitation']);pin,secret=u.path.strip('/').split('/')
                peer=dict(host='127.0.0.1',port=port,pin=pin,deviceId=phone_id or uuid.uuid4().hex)
                if a.case == 'backgroundMetadataImportsLanguagesWithoutFileChanges':
                    track=wait(lambda:next((t for t in call(c,'search_tracks',limit=20)['items'] if t['fileName']=='language-cache.wav'),None))
                    call(c,'singing_language',action='set',trackIds=[track['id']],value='ENGLISH')
                    peer['languageFixture']=dict(path='LanguageMetadata/language-cache.wav',size=(music/'LanguageMetadata/language-cache.wav').stat().st_size,duration_ms=2000)
                w=Wire(peer,auth=False);w.send(dict(op='pair',deviceId=peer['deviceId'],name='Synthetic file fixture',invitation=secret));peer['token']=w.receive()['token'];w.close()
                with_peer=lambda:Wire(peer)
                def request_once(op,**args):
                    w=with_peer()
                    try:
                        if op in ('file_begin','file_delete','file_ack'):
                            observed=w.request('file_probe',fileProtocol=3,scope=args['scope'],path=args['path'])
                            if observed.get('code')=='busy':return observed
                            if op=='file_ack':args.update(remoteVersion=observed.get('metadataVersion'),localVersion=observed.get('metadataVersion'),decision='ack')
                            else:args['expectedVersion']=observed.get('metadataVersion')
                        result=w.request(op,fileProtocol=3,**args)
                        while result.get('pending'):
                            time.sleep(.05);result=w.request('plan_status',job=result['job'])
                        return result
                    finally:w.close()
                def request(op,**args):
                    # Production may briefly hold its file gate during a refresh. Retry only the
                    # explicit pre-dispatch busy response, never a conflict/deferred/other error.
                    deadline=time.monotonic()+5
                    while True:
                        result=request_once(op,**args)
                        if result.get('code')!='busy':return result
                        assert time.monotonic()<deadline,(op,result)
                        time.sleep(.1)
                # Exercise retry against the real request limiter, without relaxing its policy.
                w=with_peer()
                try:
                    for _ in range(400):
                        limited=w.request('capabilities')
                        if limited.get('code')=='busy':break
                    else:raise AssertionError('Fixture did not reach the request limiter')
                finally:w.close()
                assert request('capabilities')['fileProtocol']==3
                print('PASS explicit busy response recovers with bounded retry; production limits unchanged',flush=True)
                initial_mapping=str(uuid.uuid4())
                scope=request('file_open',rootId=root,mapping=initial_mapping,selection=[''])['scope']
                content=b'RIFF'+bytes(4)+b'WAVE'+bytes(51)+b'1';modified=1_800_000_000_000_000_000;stamp=f"m2:{len(content)}:{modified}";operation=uuid.uuid4().hex
                assert request('file_begin',scope=scope,operation=operation,path='Fresh/A.wav',stamp=stamp,modifiedNs=modified,size=len(content),expectedStamp=None,baselineVersion='')['offset']==0
                chunk=base64.b64encode(content).decode()
                assert request('file_chunk',scope=scope,operation=operation,offset=0,data=chunk)['offset']==len(content)
                assert request('file_chunk',scope=scope,operation=operation,offset=0,data=chunk)['offset']==len(content)
                assert request('file_finish',scope=scope,operation=operation)['committed'];assert (music/'Fresh/A.wav').read_bytes()==content
                assert request('file_baseline',scope=scope,path='Fresh/A.wav')['version']==''
                acknowledgement=dict(scope=scope,path='Fresh/A.wav',operation=uuid.uuid4().hex,mutationOperation=operation,stamp=stamp,localKnown=True,baselineVersion='')
                ack=request('file_ack',**acknowledgement);assert ack['version'];assert request('file_ack',**acknowledgement)['version']==ack['version']
                assert request('file_upload_status',scope=scope,operation=operation)['state']=='acknowledged'
                assert request('file_delete',scope=scope,path='Fresh/A.wav',operation=uuid.uuid4().hex,expectedStamp=stamp,baselineVersion='')['deferred']
                deletion=uuid.uuid4().hex
                deleted=request('file_delete',scope=scope,path='Fresh/A.wav',operation=deletion,expectedStamp=stamp,baselineVersion=ack['version'])
                assert deleted.get('committed'),('file_delete',deleted)
                assert not (music/'Fresh/A.wav').exists();assert len(list((music/'Fresh').glob('.jeek-sync-*.bak')))==1
                assert request('file_ack',scope=scope,path='Fresh/A.wav',operation=uuid.uuid4().hex,mutationOperation=deletion,stamp=None,localKnown=True,baselineVersion=ack['version'])['version']
                assert request('file_probe',scope=scope,path='../outside.wav').get('deferred')
                print('PASS real TLS upload, exact chunk replay, conditional delete, explicit receipt/ack and traversal rejection',flush=True)
                conflict_mapping=initial_mapping
                conflict_scope=scope
                (music/'Conflict.wav').write_bytes(content)
                remote=request('file_probe',scope=conflict_scope,path='Conflict.wav')['metadataVersion']
                local='m2:65:1234567890000000000'
                conflict_id=hashlib.sha256('\n'.join([conflict_mapping,conflict_scope,'Conflict.wav','',local,remote]).encode()).hexdigest()
                args=dict(scope=conflict_scope,id=conflict_id,path='Conflict.wav',baselineVersion='',localVersion=local,remoteVersion=remote,reason='initial_different_content')
                assert request('file_conflict',**args)['local']['size']==65
                row=next(r for r in call(c,'lan_file_conflicts',action='list')['rows'] if r['id']==conflict_id)
                assert row['remote']['size']==64
                assert row['local']['sizeComparison']=='larger' and row['remote']['sizeComparison']=='smaller'
                assert row['local']['modifiedComparison']=='older' and row['remote']['modifiedComparison']=='newer'
                if a.ui:
                    a.ui.mkdir(parents=True,exist_ok=True)
                    subprocess.run([str(a.exe.resolve()),'--show'],env=dict(os.environ,JEEKMUSIC_DATA=str(data.resolve())),check=True,timeout=15)
                    time.sleep(1)
                    ui=['powershell','-NoProfile','-File','desktop/tools/preference-ui.ps1','-AppProcess',str(pid)]
                    subprocess.run(ui+['-Action','Dump','-Shot',str(a.ui/'desktop-notice.png')],check=True,capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=30)
                    subprocess.run(ui+['-Action','Invoke','-Id','SyncConflictNotice','-Shot',str(a.ui/'desktop-conflicts.png')],check=True,text=True,timeout=30)
                    subprocess.run(ui+['-Action','Invoke','-Name','Keep PC version','-Shot',str(a.ui/'desktop-choice.png')],check=True,text=True,timeout=30)
                    wait(lambda:request('file_conflict',**args).get('choice')=='remote')
                assert call(c,'lan_file_conflicts',action='choose',id=conflict_id,choice='remote')['waitingForPhone']
                assert request('file_conflict',**args)['choice']=='remote'
                snapshot=request('file_conflict_status',scope=conflict_scope,ids=[conflict_id])
                assert snapshot['rows'][0]['choice']=='remote' and not snapshot['missing']
                rejected=request('file_conflict_choose',scope=conflict_scope,id=conflict_id,choice='local')
                assert rejected.get('conflict') and rejected.get('reason')=='conflict_already_chosen',rejected
                assert (music/'Conflict.wav').read_bytes()==content
                assert request('file_conflict_clear',scope=conflict_scope,path='Conflict.wav',localVersion=remote,remoteVersion=remote)['cleared']
                snapshot=request('file_conflict_status',scope=conflict_scope,ids=[conflict_id])
                assert not snapshot['rows'] and snapshot['missing']==[conflict_id]
                if a.ui:
                    # Existing open window must update from a phone-side clear without manual refresh.
                    time.sleep(.5)
                    dump=subprocess.run(ui+['-Action','Dump','-Shot',str(a.ui/'desktop-cleared.png')],check=True,capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=30).stdout
                    assert 'No sync conflicts' in dump, dump
                    assert not call(c,'lan_file_conflicts',action='list')['rows']
                print('PASS real TLS conflict report, desktop MCP comparison/choice, phone retrieval, concurrent choice rejection and convergence',flush=True)
                if a.benchmark:
                    sample=music/'MetadataSample';sample.mkdir()
                    for index in range(128):
                        with (sample/f'{index:03}.wav').open('wb') as f:f.write(b'RIFF'+bytes(4)+b'WAVE');f.truncate(256*1024)
                    (sample/'album.cue').write_text('FILE "000.wav" WAVE\nTRACK 01 AUDIO\n INDEX 01 00:00:00\n')
                    samples=[]
                    for round_ in range(2):
                        request('file_probe',scope=scope,path='MetadataSample/000.wav')
                        before=call(c,'lan_sync_status')['fileSync'];start=time.perf_counter()
                        plan=request('plan',rootId=root,selection=['MetadataSample'])
                        rows=request('manifest',rootId=root,plan=plan['plan'],offset=0)['files']
                        request('file_probe',scope=scope,path='MetadataSample/000.wav')
                        after=call(c,'lan_sync_status')['fileSync']
                        result=dict(round=round_+1,files=len(rows),sampleBytes=128*256*1024,elapsedMs=round((time.perf_counter()-start)*1000,2),metadataObservations=after['metadataObservations']-before['metadataObservations'],hashBytes=after['hashBytes']-before['hashBytes'],transferBytes=after['transferBytes']-before['transferBytes'],sidecarParseBytes=after['sidecarParseBytes']-before['sidecarParseBytes'])
                        assert result['hashBytes']==0 and result['transferBytes']==0 and all('hash' not in r for r in rows)
                        if round_:assert result['sidecarParseBytes']==0
                        samples.append(result)
                    print('METADATA_SAMPLE '+json.dumps(samples),flush=True)
                # Android cases share one independent writer scope per credential, retaining the production eight-scope cap.
                if a.android:
                    adb=str(Path(os.environ.get('ANDROID_HOME','C:/Android/sdk'))/'platform-tools/adb.exe')
                    def device(*args,**kwargs):return subprocess.run([adb,'-s',a.android,*args],check=True,**kwargs)
                    device('install','-r','mobile/app/build/outputs/apk/debug/app-debug.apk',capture_output=True)
                    device('install','-r','mobile/app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk',capture_output=True)
                    device('reverse',f'tcp:{port}',f'tcp:{port}',capture_output=True)
                    if a.auto:
                        invite=urlsplit(call(c,'lan_sync_control',action='invite',host='127.0.0.1')['invitation']);writer_pin,writer_secret=invite.path.strip('/').split('/')
                        writer=dict(host='127.0.0.1',port=port,pin=writer_pin,deviceId=uuid.uuid4().hex)
                        wire=Wire(writer,auth=False);wire.send(dict(op='pair',deviceId=writer['deviceId'],name='Synthetic independent writer',invitation=writer_secret));writer['token']=wire.receive()['token'];wire.close();peer['writer']=writer
                    fixture=base64.b64encode(json.dumps(dict(peer,rootId=root,isolated=True,prefix='Matrix',publicSaf=a.public_saf)).encode()).decode()
                    try:
                        test_class=('LanAutoSyncTest' if a.auto else 'LanFileSynchronizerTest')+('#'+a.case if a.case else '')
                        result=device('shell','am','instrument','-w','-e','class','com.tinyfish.jeekmusic.data.sync.'+test_class,'-e','jeekFileFixture',fixture,'com.tinyfish.jeekmusic.debug.test/androidx.test.runner.AndroidJUnitRunner',capture_output=True,text=True,encoding='utf-8',timeout=900)
                        print(result.stdout,flush=True);assert ('OK (1 test)' if a.case else 'OK (') in result.stdout and 'FAILURES!!!' not in result.stdout
                    finally:device('reverse','--remove',f'tcp:{port}',capture_output=True)
                # Administrative recovery uses the same private store and never a remote endpoint.
                def backup(**args):
                    # FileBackups returns this exact error before dispatch if a refresh owns the gate.
                    deadline=time.monotonic()+5
                    while True:
                        result=c.call('lan_file_backups',args)
                        if not result.get('isError'):return result['structuredContent']
                        assert result.get('content')==[dict(type='text',text='File work busy; retry later')],result
                        assert time.monotonic()<deadline,result
                        time.sleep(.1)
                backups=backup(action='list')['backups'];assert backups
                call(c,'lan_sync_control',action='stop')
                row=next(r for r in backups if r['path']=='Fresh/A.wav')
                assert backup(action='restore',receipt=row['receipt'])['restored'];assert (music/'Fresh/A.wav').read_bytes()==content
                assert backup(action='purge',receipt=row['receipt'])['purged']
                assert call(c,'lan_sync_status')['fileSync']['hashBytes']==0
                print('PASS local administrator metadata-verified backup restore/cleanup; baselines unchanged; all-operation hashBytes=0',flush=True)
            finally:
                call(c,'lan_sync_control',action='stop');subprocess.run(['taskkill','/pid',str(pid),'/f'],capture_output=True)
                time.sleep(.5)

if __name__=='__main__':main()
