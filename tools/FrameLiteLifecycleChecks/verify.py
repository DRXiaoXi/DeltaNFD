"""Run on Windows x64; launch only the inert ShelfOnly apphost in an owned OS job/private desktop."""
from pathlib import Path
import hashlib,json,sys,traceback,time
from contextlib import contextmanager
from private_job import DesktopJob,api,U,W,H,D,P,S,C,B,ck,wait,post,visible,send,terminate
showAsync=api(U,'ShowWindowAsync',W.BOOL,W.HWND,C.c_int);iconic=api(U,'IsIconic',W.BOOL,W.HWND)
MINI_DIGEST=lambda p:hashlib.sha256(p.read_bytes()).hexdigest()
@contextmanager
def fixture_deployment(j):
    from private_job import K,close
    new=api(K,'CreateMutexW',H,P,W.BOOL,W.LPCWSTR);mutex=ck(new(None,False,'Local\\FrameLifeQA.'+j.token+'.qa-deployment-mutex'))
    try:yield
    finally:ck(close(mutex))
def wait_ui(j,condition,message,pid,seconds=8):
    deadline=time.monotonic()+seconds
    while time.monotonic()<deadline:
        value=condition()
        if value:return value
        if wait(j.pis[pid],50)==0:raise AssertionError((message,'owned process exited',j.errors()))
    raise AssertionError(message)

ROOT=Path(__file__).resolve().parents[4];QA=ROOT/'_buildcheck/frame-lite-20261202/qa'
EVENTS=['full-ready','full-go','restored-ready','restored-go','mini-ready','engine-start','engine-stop','retained','retained-go','focus','wait-clean','worker-cpu','worker-proc','worker-stop','stop-started','stop-permit','fault','notice','offer-ready','offer-go','shutdown','probe-enter','probe-go','locked','reopened-ready','reopened-go','restored2-ready','restored2-go']

def run(case):
    j=DesktopJob(QA,case,EVENTS);success=False
    if (QA/'r/DeltaNFD.FrameMini.dll').exists():j.report['fixtureSha256']={name:MINI_DIGEST(j.exe.parent/name) for name in ('ShelfOnly.exe','ShelfOnly.dll','ShelfOnly.runtimeconfig.json','DeltaNFD.FrameMini.dll')}
    try:
        pid=j.start(); j.ready('full-ready',pid); full=j.measure('full-shell',1)
        heavy=full['modules'][str(pid)]['heavyUi']; assert any(n.lower()=='microsoft.ui.xaml.dll' for n in heavy),heavy
        assert any(n.lower()=='microsoft.winui.dll' for n in heavy),heavy
        if case=='baseline':j.go('full-go');assert j.exit(pid)==0
        else: run_linked(j,pid,case)
        assert not j.errors() and not j.ids(),('owned processes or errors after exit',j.ids(),j.errors()); proofs=[json.loads(f.read_text(encoding='utf-8-sig')) for f in j.run.glob('result*.json')];assert proofs and all(r.get('pass') and not r.get('forbidden') and not r.get('unexpectedBackendInit') for r in proofs),proofs;j.report['winuiProofs']=[{'failed':p['failed'],'forbidden':p['forbidden'],'unexpectedBackendInit':p['unexpectedBackendInit'],'checks':p['checks']} for p in proofs];success=True
    except BaseException as ex:
        j.report['failure']=traceback.format_exc();print(j.report['failure'],file=sys.stderr)
    finally:
        j.report['passed']=success; r=j.shutdown();print(json.dumps({'passed':success,'case':case,'run':j.token,'pid':j.report['ownedEntries'],'plateaus':{k:v['simultaneousTotal'] for k,v in r['samples'].items()},'evidence':str((j.run/'measurement.json').relative_to(ROOT))},ensure_ascii=False))
    return success

def rows(j,k):return [r for r in j.rows() if r['phase']==k]

def mini_wait(j,pid,needle):
    def find():
        for h in j.mini(pid):
            c=j.controls(h,pid)
            if visible(h) and c['switch']['enabled'] and c['switch']['text']=='关闭帧格' and needle in c['status']['text']:
                assert c['switch']['class'].lower()=='button' and c['status']['class'].lower()=='static';return (h,c)
    return wait_ui(j,find,'owned mini state did not become: '+needle,pid)

def run_linked(j,pid,case):
    # Wait for owned application milestones or messages, not system foreground state.
    j.report['fixtureSha256']={name:MINI_DIGEST(j.exe.parent/name) for name in ('ShelfOnly.exe','ShelfOnly.dll','ShelfOnly.runtimeconfig.json','DeltaNFD.FrameMini.dll')};j.go('full-go')
    if case in ('normal','preference-only','deny','cancel','changed-options','mini-unavailable','drain-fail','idle-owned','exit-throw'):
        j.ready('retained',pid);rec=rows(j,'retained');assert len(rec)==1;detail=rec[0]['detail'];assert rec[0]['pid']==pid and not rows(j,'engine-start') and not rows(j,'old-ui-exit-requested');dialogs=rows(j,'native-dialog')
        if case=='normal':
            assert detail['active'] and detail['normalStarts']==1;d=j.measure('normal-active-plus-workers',3);assert len(rows(j,'worker-cpu'))==len(rows(j,'worker-proc'))==1;assert 'microsoft.winui.dll' in {s.lower() for s in d['modules'][str(pid)]['heavyUi']}
        else:
            assert j.ids()==[pid] and not detail['active'] and not rows(j,'worker-cpu')
            if case=='preference-only':assert not dialogs
            elif case=='cancel':assert len(dialogs)==1 and dialogs[0]['detail']['clicked']=='CloseButton'
            else:assert detail['issueVisible'] and detail['issueText'] and detail['fullStillVisible'] and len(dialogs)>=1,detail
            if case=='mini-unavailable':assert not rows(j,'full-drain')
            if case=='drain-fail':assert len(rows(j,'full-drain'))==1 and len(rows(j,'passive-reconnect'))==1
        j.go('retained-go');assert j.exit(pid)==0;return
    if case=='repeat':
        assert j.exit(pid)==0; lineage=[pid]; lowPids=[]
        for turn,backStage in ((1,'restored'),(2,'restored2')):
            old=lineage[-1]; j.ready('engine-start');j.ready('worker-proc');low=rows(j,'engine-start')[-1]['pid'];assert low not in lineage and old not in j.ids();j.retain(low);lowPids.append(low);h,_=mini_wait(j,low,'已开启');d=j.measure('repeat-native-'+str(turn),3);assert all(not m['heavyUi'] and not m['windowsAppRuntime'] for m in d['modules'].values());assert len(rows(j,'engine-start'))==turn and len(rows(j,'engine-stop'))==turn-1 and len(rows(j,'native-dialog'))==turn
            j.actuate(h,low,'button' if turn==1 else 'x');j.ready(backStage+'-ready',low);assert j.ids()==[low] and not j.mini(low);back=j.measure('repeat-full-'+str(turn),1);assert back['modules'][str(low)]['heavyUi'];lineage.append(low);assert len(rows(j,'engine-stop'))==turn and len(rows(j,'engine-start'))==turn and len(rows(j,'visible-return-notice'))==turn;assert not (j.run/'APPDATA/InertFrame/qa-session-pending.txt').exists()
            if turn==1:
                from private_job import K as kel
                reset=api(kel,'ResetEvent',W.BOOL,H)
                for phase in ('engine-start','engine-stop','worker-stop','worker-cpu','worker-proc'):ck(reset(j.handles[phase]))
            j.go(backStage+'-go');assert j.exit(low)==0
        assert len(set(lineage))==3 and len(rows(j,'old-ui-exit-requested'))==2 and len(rows(j,'worker-exit'))==4;j.report['repeatLineage']={'full1':lineage[0],'low1_full2':lineage[1],'low2_full3':lineage[2],'consents':2,'cleanStops':2,'automaticStarts':0};return
    if case=='start-fail':
        j.ready('engine-start');assert j.exit(pid)==0;j.ready('restored-ready');restored=rows(j,'restored-ready')[0]['pid'];j.retain(restored);assert j.ids()==[restored] and len(rows(j,'engine-stop'))==1;assert not j.mini(restored);j.go('restored-go');assert j.exit(restored)==0;ex=[e for e in rows(j,'entry-returned') if e['pid']==restored];assert ex and ex[-1]['detail']['review'];return
    assert case in ('x','button','retry-stop','session-end','crash','deployment');j.ready('engine-start');assert j.exit(pid)==0;j.ready('worker-proc');low=rows(j,'engine-start')[0]['pid'];assert low!=pid;j.retain(low);h,c=mini_wait(j,low,'已开启');d=j.measure('native-active-plus-workers',3);assert d['modules'][str(low)]['frameMiniDll'];assert all(not x['heavyUi'] for x in d['modules'].values()),d['modules'];assert len(rows(j,'engine-commit'))==1 and len(rows(j,'old-ui-exit-requested'))==1
    if case in ('x','button'):
        ck(showAsync(h,6));wait_ui(j,lambda:iconic(h),'test did not minimize the owned mini HWND',low);second=j.start();assert j.exit(second)==0;wait_ui(j,lambda:not iconic(h),'ordinary second launch did not restore owned mini HWND',low);hc=mini_wait(j,low,'已开启');assert hc[0]==h and len(j.ids())==3 and len(rows(j,'engine-start'))==1 and not rows(j,'engine-stop') and len(rows(j,'full-ready'))==1;j.report['actions'].append({'verifiedSecondLaunch':second,'sameRestoredMiniHwnd':h,'sameMiniPid':low,'noAdditionalStart':True,'noFullUiLoaded':True})
    if case=='crash':
        # Only terminate the pinned foreground fixture candidate in THIS job and exact image; never a name sweep or OS process.
        from private_job import openProc, close,psutil
        assert low in j.ids() and Path(psutil.Process(low).exe()).resolve()==j.exe.resolve();kill=ck(openProc(0x101001,False,low))
        try:ck(terminate(kill,81))
        finally:ck(close(kill))
        assert j.exit(low)==81;deadline=time.monotonic()+5
        while j.ids() and time.monotonic()<deadline:time.sleep(.05)
        assert not j.ids() and len(rows(j,'worker-exit'))==2 and not rows(j,'engine-stop');marker=j.run/'APPDATA/InertFrame/qa-session-pending.txt';original=marker.read_bytes();assert original
        fresh=j.start();j.ready('reopened-ready',fresh);assert j.ids()==[fresh] and len(rows(j,'engine-start'))==1;j.go('reopened-go');assert j.exit(fresh)==0 and original==marker.read_bytes() and len(rows(j,'visible-recovery-notice'))>=1 and not rows(j,'restored-ready');j.report['crashBoundary']='Pinned owned process terminated. Separate BCL workers notice parent exit. Inert pending marker survives; fresh UI refuses to replay. Not a real device recovery.';return
    if case=='deployment':
        with fixture_deployment(j):
            h2,m=mini_wait(j,low,'等待');assert h==h2;j.report['actions'].append({'scopedDeploymentNotice':m['status']['text']});j.actuate(h,low,'x');assert j.exit(low)==0 and len(rows(j,'engine-stop'))==1 and not rows(j,'restored-ready')
        return
    if case=='session-end':
        ret=S();ck(send(h,0x11,0,None,2,2000,B(ret)));assert ret.value==1;ck(post(h,0x16,1,0));j.report['actions'].append({'testOnlyWindowMessage':'WM_QUERYENDSESSION then WM_ENDSESSION(TRUE)','pid':low,'hwnd':h});assert j.exit(low)==0 and len(rows(j,'engine-stop'))==1 and not rows(j,'restored-ready');return
    j.actuate(h,low,'x' if case=='x' else 'button')
    if case=='retry-stop':
        h2,err=mini_wait(j,low,'重试');assert h2==h and '收尾' in err['status']['text'] and len(rows(j,'engine-stop'))==1 and not rows(j,'restored-ready') and len(j.ids())==3;j.report['actions'].append({'retryFeedback':err['status']['text'],'oldPidStillOwner':low});j.actuate(h,low,'x')
    j.ready('restored-ready',low);assert j.ids()==[low] and not j.mini(low) and len(rows(j,'engine-stop'))==(2 if case=='retry-stop' else 1)
    assert rows(j,'restored-ready')[0]['detail']['page']=='FramePage' and rows(j,'restored-ready')[0]['pid']==low;back=j.measure('restored-full-shell',1);assert any(n.lower()=='microsoft.winui.dll' for n in back['modules'][str(low)]['heavyUi']);assert not (j.run/'APPDATA/InertFrame/qa-session-pending.txt').exists();j.go('restored-go');assert j.exit(low)==0;assert not any(r['detail']['review'] for r in rows(j,'entry-returned') if r['pid']==low)


if __name__=='__main__':sys.exit(0 if all(run(x) for x in sys.argv[1:] or ['baseline']) else 1)
