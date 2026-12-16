"""Independent Windows observer. Creates a never-switched desktop and only a private, SHA-gated QA apphost.
Reads memory counters and mapped images of that process and identity-checked children, never the user's desktop.
"""
import ctypes as c,os,json,sys,time,uuid,subprocess,statistics,re
from ctypes import wintypes as w
from pathlib import Path
D=w.DWORD; H=w.HANDLE; P=c.c_void_p; S=c.c_size_t; W=w.LPCWSTR; B=w.BOOL; U=w.UINT; WBUF=w.LPWSTR
WIN=c.WinDLL('user32',use_last_error=True); K=c.WinDLL('kernel32',use_last_error=True); PS=c.WinDLL('psapi',use_last_error=True)
def api(lib,name,ret,*args):f=getattr(lib,name);f.restype=ret;f.argtypes=list(args);return f
class SI(c.Structure):_fields_=[('cb',D),('res',WBUF),('desk',WBUF),('title',WBUF),*[(n,D) for n in 'x y xs ys cx cy fill flags'.split()],('show',w.WORD),('res2',w.WORD),('ptr',P),('i',H),('o',H),('e',H)]
class PI(c.Structure):_fields_=[('process',H),('thread',H),('pid',D),('tid',D)]
class BASIC(c.Structure):_fields_=[('base',P),('alloc',P),('allocprot',D),('partition',w.WORD),('size',S),('state',D),('prot',D),('kind',D)]
class PMC(c.Structure):_fields_=[('cb',D),('pageFaults',D)]+[(n,S) for n in ['peakWorkingSet','workingSet','peakPoolPaged','poolPaged','peakPoolNonPaged','poolNonPaged','pagefile','peakPagefile','privateBytes']]
class ENTRY(c.Structure):_fields_=[('sz',D),('use',D),('pid',D),('heap',S),('m',D),('threads',D),('ppid',D),('basepri',w.LONG),('flags',D),('name',w.WCHAR*260)]
class SYS(c.Structure):_fields_=[('arch',D),('pg',D),('minimum',P),('maximum',P),('mask',S),('count',D),('type',D),('granularity',D),('level',w.WORD),('revision',w.WORD)]
close=api(K,'CloseHandle',B,H); makeDesktop=api(WIN,'CreateDesktopW',H,W,W,P,D,D,P);closeDesktop=api(WIN,'CloseDesktop',B,H)
openEvent=api(K,'OpenEventW',H,D,B,W);setEvent=api(K,'SetEvent',B,H)
create=api(K,'CreateProcessW',B,W,WBUF,P,P,B,D,P,W,c.POINTER(SI),c.POINTER(PI));wait=api(K,'WaitForSingleObject',D,H,D);exitcode=api(K,'GetExitCodeProcess',B,H,c.POINTER(D));openp=api(K,'OpenProcess',H,D,B,D)
memory=api(PS,'GetProcessMemoryInfo',B,H,c.POINTER(PMC),D);vq=api(K,'VirtualQueryEx',S,H,P,c.POINTER(BASIC),S);mfile=api(PS,'GetMappedFileNameW',D,H,P,WBUF,D);fpath=api(K,'QueryFullProcessImageNameW',B,H,D,WBUF,c.POINTER(D));sysinfo=api(K,'GetNativeSystemInfo',None,c.POINTER(SYS));
ss=api(K,'CreateToolhelp32Snapshot',H,D,D);pfirst=api(K,'Process32FirstW',B,H,c.POINTER(ENTRY));pnext=api(K,'Process32NextW',B,H,c.POINTER(ENTRY));
gettimes=api(K,'GetProcessTimes',B,H,c.POINTER(c.c_ulonglong),c.POINTER(c.c_ulonglong),c.POINTER(c.c_ulonglong),c.POINTER(c.c_ulonglong));
def ok(x):
    if not x:raise c.WinError(c.get_last_error())
    return x
def save(p,x):p.write_text(json.dumps(x,ensure_ascii=False,indent=2),encoding='utf8')
def tree(pid):
    hand=ss(2,0);assert hand!=P(-1).value
    try:
        ent=ENTRY();ent.sz=c.sizeof(ent);ok(pfirst(hand,c.byref(ent)));rows={}
        while True:
            rows[ent.pid]=(ent.ppid,ent.name)
            if not pnext(hand,c.byref(ent)):break
        assert c.get_last_error()==18
    finally:close(hand)
    out={}; todo=[pid];
    while todo:
        p=todo.pop()
        for k,(parent,n) in rows.items():
            if parent==p and k!=pid and k not in out:out[k]={'name':n,'ppid':p};todo.append(k)
    return out
def pathof(h):
    buff=c.create_unicode_buffer(32768);cap=D(len(buff));ok(fpath(h,0,buff,c.byref(cap)));return buff.value
def timesof(h):
    a,b,u,k=(c.c_ulonglong() for _ in range(4));ok(gettimes(h,*[c.byref(x) for x in [a,b,u,k]]));return {'createdUtcTicks':a.value+504911232000000000,'exitUtcTicks':b.value+504911232000000000 if b.value else None}
def mem(h):
    q=PMC();q.cb=c.sizeof(q);ok(memory(h,c.byref(q),q.cb));return {'privateBytes':q.privateBytes,'workingSet':q.workingSet}
def maps(h):
    q=SYS();sysinfo(c.byref(q)); base=q.minimum;found=set();paths={};err=[];unknownMapped=0;v=BASIC();b=c.create_unicode_buffer(32768);regions=0
    while base<=q.maximum:
        z=vq(h,base,c.byref(v),c.sizeof(v));
        if z==0:
            if c.get_last_error()==87 and base >= q.maximum-65536:break
            raise c.WinError(c.get_last_error())
        regions+=1
        if v.state==0x1000 and v.kind in (0x1000000,0x40000) and v.alloc not in found:
            # PE/IL sections include both images and regular file-backed CLR mapped views.
            found.add(v.alloc);n=mfile(h,v.base,b,len(b));
            if n:
                path=b.value;paths.setdefault(path,[]).append('MEM_IMAGE' if v.kind==0x1000000 else 'MEM_MAPPED')
            elif v.kind==0x1000000:err.append({'base':hex(v.base),'error':c.get_last_error()})
            else:unknownMapped+=1 # anonymous file mappings need not have backing-file names
        assert v.size>0 and v.base+v.size>base; base=v.base+v.size
    names=sorted(set(p.rsplit('\\',1)[-1] for p in paths)); cats={}
    regex={'winui_xaml':r'^(?:Microsoft\.WinUI|Microsoft\.UI\.Xaml(?:\.|$)|Windows\.UI\.Xaml(?:\.|$)|WinUIEdit\.)','winAppSdkFoundation':r'^(?:Microsoft\.WindowsAppRuntime(?:\.|$)|Microsoft\.Windows\.ApplicationModel\.(?:DynamicDependency|WindowsAppRuntime)|WindowsAppRuntime\.|CoreMessagingXP\.|Microsoft\.Internal\.FrameworkUdk\.)','dotnetHostRuntime':r'^(?:coreclr|clrjit|clrgc|hostfxr|hostpolicy|System\.Private\.CoreLib)\.dll$','winRT_projection':r'^(?:winrt\.runtime|microsoft\.windows\.sdk\.net)\.dll$','frame':r'^DeltaNFD(?:\.FrameMini)?\.dll$','otherWindowsUI':r'^(?:Microsoft\.UI\.dll$|Microsoft\.UI\.(?:Input|Windowing)|Windows\.UI\.dll$)'}
    for label,rx in regex.items():cats[label]=[n for n in names if re.search(rx,n,re.I)]
    return {'virtualRegionsWalked':regions,'fileBacked':{p:sorted(set(k)) for p,k in sorted(paths.items())},'imageNameErrors':err,'anonymousMappedWithoutFile':unknownMapped,'groups':cats}
def scenario(branch,case):
    branch=Path(branch).resolve(strict=True);proj=branch.parent; assert '/_buildcheck/frame-lite-20261202/wire/' in proj.as_posix() and branch.name==('original' if case=='natural' else 'single-probe')
    run=proj/('run-'+case+'-'+uuid.uuid4().hex[:8]);run.mkdir();gid=uuid.uuid4();root=run/gid.hex;root.mkdir();(root/'isolated-test.marker').write_text(str(gid),encoding='ascii');(run/'scenario.txt').write_text(case,encoding='ascii')
    desktop='FrameWireQA_'+uuid.uuid4().hex;hdesk=ok(makeDesktop(desktop,None,None,0,0x1ff,None));hp=None;owned={}; captures={};errors=[];code=None; started=time.monotonic()
    try:
        exe=branch/'FrameLiteWireHost.exe';args=[str(exe),str(run),gid.hex,desktop];startup=SI();startup.cb=c.sizeof(startup);startup.desk=desktop;info=PI();cmd=c.create_unicode_buffer(subprocess.list2cmdline(args));
        env={k:v for k,v in os.environ.items() if k.upper() not in {'DELTANFD_BACKEND_ROOT','DELTANFD_BACKEND_ISOLATED_ROOT','DELTANFD_BACKEND_ISOLATED_ID','DOTNET_STARTUP_HOOKS','DOTNET_ADDITIONAL_DEPS','DOTNET_SHARED_STORE','DOTNET_ROLL_FORWARD','DOTNET_ROLL_FORWARD_TO_PRERELEASE','DOTNET_HOST_PATH','COMPLUS_ENABLEPROFILING','CORECLR_ENABLE_PROFILING','COR_ENABLE_PROFILING'}}
        env.update({'DOTNET_NOLOGO':'1','DOTNET_CLI_TELEMETRY_OPTOUT':'1','DOTNET_DISABLE_GUI_ERRORS':'1'});en=c.create_unicode_buffer('\0'.join(k+'='+v for k,v in sorted(env.items(),key=lambda x:x[0].upper()))+'\0\0');
        ok(create(str(exe),cmd,None,None,False,0x08000400,c.cast(en,P),str(branch),c.byref(startup),c.byref(info)));hp=info.process;close(info.thread);pid=info.pid
        print(case,'private desktop',desktop,'pid',pid,'evidence',run,flush=True)
        while wait(hp,30)==258:
            if time.monotonic()-started>185:raise TimeoutError('QA process did not finish; no terminate privilege requested')
            for path in sorted(run.glob('phase-*.json')):
                stage=path.stem.removeprefix('phase-');
                if stage in captures:continue
                data=json.loads(path.read_text(encoding='utf8'));assert data['pid']==pid
                rows=tree(pid); fronts={pid:hp};
                for child,meta in rows.items():
                    if meta['ppid']!=pid or meta['name'].lower() not in ['deltanfd.backend.procman.exe','deltanfd.backend.cpuframe.exe']:raise ValueError('unexpected descendant '+str(meta))
                    if child not in owned:
                        key=ok(openp(0x101410,False,child));image=pathof(key);assert Path(image).resolve()==(branch/'Backends'/meta['name']).resolve();owned[child]=key
                    fronts[child]=owned[child]
                if case=='steady' and stage=='running':
                    assert wait(hp,30000)==258 and set(rows)==set(tree(pid)), 'steady process or descendants changed'
                samples=[]
                for _ in range(5):
                    raw={k:mem(v) for k,v in fronts.items()};samples.append({'frontend':raw[pid],'processes':raw,'treeSum':{k:sum(v[k] for v in raw.values()) for k in ['privateBytes','workingSet']}});time.sleep(.18)
                mapped=maps(hp)
                for k in ['winui_xaml','winAppSdkFoundation','dotnetHostRuntime','winRT_projection','frame']:print('  ',stage,k,mapped['groups'][k],flush=True)
                observed={'sourceEvent':path.name,'stage':stage,'privateDesktop':desktop,'tree':{p:{'image':pathof(v),'ppid':rows.get(p,{}).get('ppid'),**timesof(v)} for p,v in fronts.items()},'workersAlreadyExited':{p:wait(v,0)==0 for p,v in owned.items() if p not in rows},'samples':samples,'median':{kind:{key:int(statistics.median(s[kind][key] for s in samples)) for key in ['privateBytes','workingSet']} for kind in ['frontend','treeSum']},'maps':mapped}
                if mapped['imageNameErrors']: errors.append(f'{stage} unclassified mapped images: '+str(mapped['imageNameErrors']))
                if stage=='running':
                    if set(rows)!={obj['pid'] for obj in data['status']['clients']}:errors.append('IPC clients/tree mismatch')
                    if len(rows)!=2:errors.append('expected exactly two worker images while running')
                elif rows:errors.append(f'{stage} still has {len(rows)} live workers')
                if stage=='stopped' and set(owned)!=set(observed['workersAlreadyExited']):errors.append('worker exit handles not observed')
                if any(not b for b in observed['workersAlreadyExited'].values()):errors.append('child handle not signaled')
                if 'DeltaNFD.FrameMini.dll' not in mapped['groups']['frame'] or 'DeltaNFD.dll' not in mapped['groups']['frame']:errors.append('missing real DLL mapping')
                captures[stage]=observed;save(run/('observation-'+stage+'.json'),observed);(run/('continue-'+stage)).touch()
                if 'signal' in data:
                    ev=ok(openEvent(2,False,data['signal']))
                    try:ok(setEvent(ev))
                    finally:close(ev)
        ec=D();ok(exitcode(hp,c.byref(ec)));code=ec.value
    except Exception as exc:
        errors.append('observer: '+repr(exc))
        # An observation failure releases private fixture barriers to allow its normal cleanup.
        # Never hide an unexpected descendant, switch desktops, kill processes or lower the tests.
        for stage in ['not-running','running','stopped']:(run/('continue-'+stage)).touch()
        if hp and wait(hp,35000)==0:
            ec=D();ok(exitcode(hp,c.byref(ec)));code=ec.value
    finally:
        for h in owned.values():close(h)
        if hp:close(hp)
        closeDesktop(hdesk)
    logs=[]
    for f in [run/'cpuframe.jsonl',run/'procman.jsonl']:
        if f.exists():logs.extend(json.loads(x) for x in f.read_text(encoding='utf8').splitlines())
    commands=[{'module':r['module'],'cmd':r['details']['Command'],'result':r['details']['Status'],'sid':r['details']['SessionId'],'rid':r['details']['RequestId'],'frameActive':r['details']['frameActive'],'startupRecovery':r['details']['startupRecovery'],'utc':r['utc']} for r in sorted(logs,key=lambda r:r['utc']) if r['kind']=='command'];errors+=checkcommands(case,commands,logs,code)
    if code!=0:errors.append('host exit code '+str(code));
    if code==0 and case=='failure':
        e=next(iter(root.glob('official-backend-unconfirmed/procman.json')),None); ev=json.loads(e.read_text('utf8')) if e else {}; pc=next((r for r in logs if r['module']=='procman' and r['kind']=='boot'),{});
        if not (ev.get('Module')=='procman' and ev.get('Phase')=='unconfirmed' and ev.get('Command')=='procman.restore-all' and ev.get('Reason')=='restore-failed' and ev.get('Pid')==pc.get('pid') and ev.get('Path')==pc.get('details',{}).get('image') and ev.get('SessionId') in {r['sid'] for r in commands if r['module']=='procman'}):errors.append('durable pending evidence missing or wrong worker identity')
    if code==0 and case=='jit':
        names=set(json.loads((run/'jit-events.json').read_text('utf8'))); expected={'DeltaNFD.Native.FrameMiniWindow::TryCreate','DeltaNFD.Services.LowFrameEngine::StartAsync','DeltaNFD.Services.LowFrameEngine::StopAsync','DeltaNFD.Services.LowFrameEngine+LiveOperations::ActivateAsync','DeltaNFD.Services.LowFrameEngine+LiveOperations::RestoreAndDrainAsync','DeltaNFD.Services.Backends.BackendClient::HandshakeAsync'}
        if expected-names:errors.append('missing actual runtime JIT evidence: '+str(expected-names))
    out={'run':str(run),'scenario':case,'elapsedSeconds':round(time.monotonic()-started,2),'privateDesktopNeverSwitched':True,'hostExitCode':code,'errors':errors,'pass':not errors,'commandSequence':commands,'workerBoots':[r for r in logs if r['kind']=='boot'],'workerExits':[r for r in logs if r['kind']=='exit'],'captures':{k:{'frontAndTreeMedian':v['median'],'moduleClassification':v['maps']['groups'],'totalProcessCount':len(v['tree'])} for k,v in captures.items()}};save(run/'result.json',out);print(json.dumps({'case':case,'code':code,'errors':errors},ensure_ascii=False),flush=True);return not errors

def checkcommands(case,commands,logs,code):
    if code:return []
    issues=[];cmd=[r['cmd'] for r in commands];clean=case in ('default','legitimate','jit','failure','steady')
    no_op={'cpuframe.status','procman.status','cpuframe.reconcile','procman.reconcile','cpuframe.power.incomplete','procman.rules.list'}
    if case in ('natural','old-game-journal') and logs:issues.append('preflight denial launched a worker')
    if case=='preexisting' and (not cmd or not set(cmd)<=no_op or 'procman.reconcile' not in cmd or any(r['frameActive'] for r in commands)):issues.append('old held lease was not quarantined before any writes')
    if case=='preexisting' and any(sum(r['kind']=='boot' and r['module']==m for r in logs)!=1 or sum(r['kind']=='exit' and r['module']==m and r['details']['ec']==0 for r in logs)!=1 for m in ['procman','cpuframe']):issues.append('existing-lease observation workers not accounted for')
    if clean:
        # Verify authenticated sessions, exact-identity ordering and independent cleanup, not just final UI text.
        for m in ['cpuframe','procman']:
            if len(set(r['sid'] for r in commands if r['module']==m))!=1:issues.append('worker was replaced: '+m)
            if sum(r['kind']=='boot' and r['module']==m for r in logs)!=1 or sum(r['kind']=='exit' and r['module']==m and r['details']['ec']==0 for r in logs)!=1:issues.append('boot/exit mismatch '+m)
            if not any(r['kind']=='heartbeat' and r['module']==m for r in logs):issues.append('no pushed heartbeat '+m)
        allow=no_op|{'procman.ccd.frame.sync','procman.background.frame.sync','cpuframe.monitor.start','cpuframe.gamepower.apply','cpuframe.tweaks.revert','cpuframe.power.unlock','cpuframe.restore','procman.restore-all'}
        if set(cmd)-allow:issues.append('unexpected commands: '+str(set(cmd)-allow))
        if len({r['rid'] for r in commands})!=len(cmd):issues.append('request id reused')
        first=next((j for j,r in enumerate(commands) if r['cmd'] not in no_op),len(commands));end=next((j for j,r in enumerate(commands) if r['startupRecovery']),len(commands))
        if not first or any(r['frameActive'] or r['startupRecovery'] for r in commands[:first]):issues.append('preflight did not keep frame OFF')
        if end<=first or any(not r['frameActive'] or r['startupRecovery'] for r in commands[first:end]):issues.append('commands while running mismatch durable settings')
        if end==len(commands) or any(r['frameActive'] or not r['startupRecovery'] for r in commands[end:]):issues.append('cleanup did not keep explicit recovery marker until drain')
        subsets=[['cpuframe.reconcile','cpuframe.power.incomplete','cpuframe.monitor.start','cpuframe.gamepower.apply','cpuframe.tweaks.revert','cpuframe.power.unlock','cpuframe.status','cpuframe.restore','cpuframe.reconcile','cpuframe.status'],['procman.status','procman.reconcile','procman.rules.list','procman.background.frame.sync','procman.status','procman.background.frame.sync','procman.restore-all']]
        if case!='failure':subsets[1]+=['procman.reconcile','procman.status']
        for s in subsets:
            pos=-1
            for item in s:
                try:pos=cmd.index(item,pos+1)
                except ValueError:issues.append(f'missing/out-of-order {item}');break
        if case=='legitimate':
            if not any(r['kind']=='heartbeat' and r['module']=='procman' and r['details']['heldChangeCount']==r['details']['unreconciledCount']==r['details']['framePriority']['backupCount']==3 for r in logs):issues.append('legitimate priority backup not observed')
            if not any(r['kind']=='heartbeat' and r['module']=='cpuframe' and r['details']['gameRunning'] and r['details']['gamePowerRestorePending']==1 for r in logs):issues.append('legitimate game power backup not observed')
        if case=='failure' and not any(r['cmd']=='procman.restore-all' and r['result']=='failed' for r in commands):issues.append('failure injection missing')
    return issues
if __name__=='__main__':sys.exit(0 if scenario(sys.argv[1],sys.argv[2]) else 1)
