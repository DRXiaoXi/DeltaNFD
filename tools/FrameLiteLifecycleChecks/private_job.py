"""Win64 fixture-only desktop and kill-on-close Job. Queries only Job members, never enumerates the user desktop."""
import ctypes as C, ctypes.wintypes as W, json, os, statistics, subprocess, time, uuid
from pathlib import Path
import psutil

B=C.byref; H=W.HANDLE; D=W.DWORD; P=C.c_void_p; S=C.c_size_t; U=C.WinDLL('user32',use_last_error=True); K=C.WinDLL('kernel32',use_last_error=True)
def api(lib,name,restype,*args):
    f=getattr(lib,name); f.restype=restype;f.argtypes=args;return f
def ck(v):
    if not v:raise C.WinError(C.get_last_error());
    return v

defn=api(U,'CreateDesktopW',H,W.LPCWSTR,W.LPCWSTR,P,D,D,P); dclose=api(U,'CloseDesktop',W.BOOL,H); din=api(U,'OpenInputDesktop',H,D,W.BOOL,D); ws=api(U,'GetProcessWindowStation',H);uinfo=api(U,'GetUserObjectInformationW',W.BOOL,H,C.c_int,P,D,C.POINTER(D)); thisDesk=api(U,'GetThreadDesktop',H,D); threadId=api(K,'GetCurrentThreadId',D);attach=api(U,'SetThreadDesktop',W.BOOL,H)
createJob=api(K,'CreateJobObjectW',H,P,W.LPCWSTR);setJob=api(K,'SetInformationJobObject',W.BOOL,H,C.c_int,P,D);queryJob=api(K,'QueryInformationJobObject',W.BOOL,H,C.c_int,P,D,C.POINTER(D)); assign=api(K,'AssignProcessToJobObject',W.BOOL,H,H);close=api(K,'CloseHandle',W.BOOL,H);resume=api(K,'ResumeThread',D,H)
createEvt=api(K,'CreateEventW',H,P,W.BOOL,W.BOOL,W.LPCWSTR);signal=api(K,'SetEvent',W.BOOL,H);wait=api(K,'WaitForSingleObject',D,H,D); waitN=api(K,'WaitForMultipleObjects',D,D,C.POINTER(H),W.BOOL,D);exitCode=api(K,'GetExitCodeProcess',W.BOOL,H,C.POINTER(D));openProc=api(K,'OpenProcess',H,D,W.BOOL,D)
class SI(C.Structure): _fields_=[('cb',D),('lpReserved',W.LPWSTR),('lpDesktop',W.LPWSTR),('lpTitle',W.LPWSTR),('dwX',D),('dwY',D),('dwXSize',D),('dwYSize',D),('dwXCountChars',D),('dwYCountChars',D),('dwFillAttribute',D),('dwFlags',D),('wShowWindow',W.WORD),('cbReserved2',W.WORD),('lpReserved2',P),('hStdInput',H),('hStdOutput',H),('hStdError',H)]
class PI(C.Structure): _fields_=[('hprocess',H),('hthread',H),('pid',D),('tid',D)]
launch=api(K,'CreateProcessW',W.BOOL,W.LPCWSTR,W.LPWSTR,P,P,W.BOOL,D,P,W.LPCWSTR,C.POINTER(SI),C.POINTER(PI));terminate=api(K,'TerminateProcess',W.BOOL,H,W.UINT)
class Basic(C.Structure): _fields_=[('ProcessTime',C.c_int64),('JobTime',C.c_int64),('LimitFlags',D),('MinWS',S),('MaxWS',S),('ActiveLimit',D),('Affinity',S),('Priority',D),('Scheduling',D)]
class Extended(C.Structure): _fields_=[('basic',Basic),('io',C.c_uint64*6),('procMem',S),('jobMem',S),('peakProc',S),('peakJob',S)]
class JobIds(C.Structure): _fields_=[('assigned',D),('count',D),('pids',S*64)]
class Module(C.Structure): _fields_=[('size',D),('modid',D),('pid',D),('globalrefs',D),('processrefs',D),('base',P),('length',D),('hmodule',H),('name',W.WCHAR*256),('path',W.WCHAR*260)]
snapshot=api(K,'CreateToolhelp32Snapshot',H,D,D);modFirst=api(K,'Module32FirstW',W.BOOL,H,C.POINTER(Module));modNext=api(K,'Module32NextW',W.BOOL,H,C.POINTER(Module))
WNDPROC=C.WINFUNCTYPE(W.BOOL,W.HWND,W.LPARAM);enumDesk=api(U,'EnumDesktopWindows',W.BOOL,H,WNDPROC,W.LPARAM);visible=api(U,'IsWindowVisible',W.BOOL,W.HWND);enabled=api(U,'IsWindowEnabled',W.BOOL,W.HWND);wpid=api(U,'GetWindowThreadProcessId',D,W.HWND,C.POINTER(D));klass=api(U,'GetClassNameW',C.c_int,W.HWND,W.LPWSTR,C.c_int);child=api(U,'GetDlgItem',W.HWND,W.HWND,C.c_int);send=api(U,'SendMessageTimeoutW',S,W.HWND,W.UINT,S,P,W.UINT,W.UINT,C.POINTER(S));post=api(U,'PostMessageW',W.BOOL,W.HWND,W.UINT,S,C.c_ssize_t)

def name(h):
    t=C.create_unicode_buffer(512); n=D();ck(uinfo(h,2,t,C.sizeof(t),B(n)));return t.value

def modules(pid):
    # ToolHelp lists loader DLLs; CoreCLR can map managed assemblies as data, so also collect mapped-file names.
    p=psutil.Process(pid); mm=sorted({Path(x.path).name for x in p.memory_maps() if x.path.lower().endswith(('.exe','.dll'))},key=str.casefold)
    h=snapshot(0x18,pid); assert h not in (None,C.c_void_p(-1).value),C.WinError(C.get_last_error());m=Module();m.size=C.sizeof(m); native=[]
    try:
        ck(modFirst(h,B(m)))
        while True:
            native.append(m.name)
            if not modNext(h,B(m)):
                if C.get_last_error()!=18:raise C.WinError(C.get_last_error())
                break
    finally:ck(close(h))
    union=sorted(set(mm+native),key=str.casefold)
    def group(v):
        s=v.casefold()
        if s.startswith(('microsoft.ui.xaml','microsoft.winui','windows.ui.xaml')):return 'WinUI/XAML'
        if s.startswith(('presentationframework','presentationcore','wpfgfx','windowsbase','system.xaml','directwriteforwarder')):return 'WPF'
        if s.startswith(('msedgewebview2','webview2loader','microsoft.web.webview2','webviewhost','embeddedbrowserwebview','edgehtml')):return 'WebView'
        if s.startswith('system.windows.forms'): return 'WinForms'
    return {'toolhelp':sorted(set(native),key=str.casefold),'mappedFiles':mm,'heavyUi':{x:group(x) for x in union if group(x)},'coreClr':any(x.lower()=='coreclr.dll' for x in union),'windowsAppRuntime':any(x.lower()=='microsoft.windowsappruntime.dll' for x in union),'windowsAppSdkBootstrapping':[x for x in union if 'windowsappruntime' in x.lower()],'frameMiniDll':any(x.lower()=='deltanfd.framemini.dll' for x in union)}

class DesktopJob:
    def __init__(self,qa,case,events):
        self.qa=Path(qa).resolve();assert self.qa.parts[-3:]==('_buildcheck','frame-lite-20261202','qa');self.exe=self.qa/'r/ShelfOnly.exe';assert self.exe.is_file() and not (self.exe.parent/'Backends').exists() and all(p.name=='DeltaNFD.FrameMini.dll' for p in self.exe.parent.glob('DeltaNFD*.dll'))
        self.token=uuid.uuid4().hex;self.dname='FrameLifeQA_'+self.token;self.run=self.qa/'runs'/self.token;self.run.mkdir(parents=True);(self.run/'case.txt').write_text(case,encoding='utf-8');self.handles={};self.procs={};self.pis={};self.desktop=None;self.job=None;self.case=case
        self.report={'case':case,'id':self.token,'privateDesktop':self.dname,'requestedSwitchRight':False,'switchCalled':False,'neverUsesInputDesktopPixelsOrInput':True,'desktopAssignedAtCreation':True,'jobKillOnClose':True,'jobAssignedBeforeResume':True,'samples':{},'events':{},'ownedEntries':[],'actions':[]}
        primary=ck(din(0,False,1))
        try:assert name(primary)!=self.dname
        finally:ck(dclose(primary))
        self.desktop=ck(defn(self.dname,None,None,0,0xC7,None));assert name(self.desktop)==self.dname
        self.priorThreadDesk=ck(thisDesk(threadId())); ck(attach(self.desktop));assert name(thisDesk(threadId()))==self.dname # Only this controller thread changes desktop; the user's input desktop never switches.
        self.job=ck(createJob(None,None));x=Extended();x.basic.LimitFlags=0x2000;ck(setJob(self.job,9,B(x),C.sizeof(x)))
        for e in events:self.handles[e]=ck(createEvt(None,True,False,'Local\\FrameLifeQA.'+self.token+'.'+e))
        self.env={k:v for k,v in os.environ.items() if not k.upper().startswith(('DELTANFD_','CORECLR_','COR_','DOTNET_STARTUP_HOOKS','COMPLUS_','FRAME_LIFE_QA_'))}
        for k in ('APPDATA','LOCALAPPDATA','TEMP','TMP'):
            d=self.run/k;d.mkdir();self.env[k]=str(d)
        # Keep CoreCLR diagnostics at shipping defaults. Never trim a job working set or force GC.
        for k in list(self.env):
            if k.upper().startswith(('DOTNET_ENABLEDIAGNOSTICS','DOTNET_DIAGNOSTICPORTS')):self.env.pop(k)
        self.env.update(FRAME_LIFE_QA_TOKEN=self.token,DOTNET_CLI_TELEMETRY_OPTOUT='1');self.report['coreClrDiagnostics']='shipping default, no override'
    def start(self,args=()):
        block=C.create_unicode_buffer('\0'.join(k+'='+v for k,v in sorted(self.env.items(),key=lambda x:x[0].upper()))+'\0\0');cmd=C.create_unicode_buffer(subprocess.list2cmdline([str(self.exe),*args]));si=SI();si.cb=C.sizeof(si);si.lpDesktop=name(ws())+'\\'+self.dname;pi=PI()
        ck(launch(str(self.exe),cmd,None,None,False,0x08000404,block,str(self.exe.parent),B(si),B(pi)))
        try:
            if not assign(self.job,pi.hprocess):
                err=C.get_last_error();terminate(pi.hprocess,90);raise C.WinError(err)
            self.pis[pi.pid]=pi.hprocess;assert resume(pi.hthread)!=0xffffffff
        finally:ck(close(pi.hthread))
        self.report['ownedEntries'].append({'pid':pi.pid,'args':list(args)});return pi.pid
    def ids(self):
        m=JobIds();ck(queryJob(self.job,3,B(m),C.sizeof(m),None));assert m.count<=63;return sorted(int(k) for k in m.pids[:m.count])
    def go(self,e):ck(signal(self.handles[e]));self.report['actions'].append({'event':e,'at':time.time()})
    def ready(self,e,pid=None,ms=45000):
        hs=[self.handles[e]]+([self.pis[pid]] if pid in self.pis else []);q=(H*len(hs))(*hs);r=waitN(len(hs),q,False,ms)
        if r!=0:raise RuntimeError(f'{e}: wait={r}, job={self.ids()}, errors={self.errors()}')
        self.report['events'][e]=time.time()
    def errors(self):return [p.read_text(encoding='utf-8')[:1500] for p in self.run.glob('error-*.txt')]
    def exit(self,pid,ms=15000):
        h=self.pis.get(pid);assert h;assert wait(h,ms)==0,('process did not exit',pid);r=D();ck(exitCode(h,B(r)));return r.value
    def retain(self,pid):
        assert pid in self.ids();self.pis.setdefault(pid,ck(openProc(0x101000,False,pid))) if pid not in self.pis else None
    def rows(self):
        r=[]
        for f in self.run.glob('events-*.jsonl'):
            r.extend(json.loads(line) for line in f.read_text(encoding='utf-8-sig').splitlines() if line)
        return sorted(r,key=lambda x:x['utc'])
    def measure(self,stage,expected_count):
        # One steady plateau, 9 simultaneous process-tree samples over two seconds; no GC or working-set trimming.
        time.sleep(.5);ids=self.ids();assert len(ids)==expected_count,(stage,ids)
        start=time.monotonic();points=[];identity={};mods={}
        for pid in ids:
            p=psutil.Process(pid); image=Path(p.exe()).resolve(); assert image==self.exe or image.name in {'FrameLifeBackend.exe'},image
            assert image.is_relative_to(self.qa);identity[str(pid)]={'pid':pid,'parentPid':p.ppid(),'imageName':image.name,'createdUnix':p.create_time(),'fixtureArgs':p.cmdline()[1:]};mods[str(pid)]=modules(pid)
        for n in range(9):
            assert self.ids()==ids,('job changed during steady interval',stage);vals={}
            for pid in ids:
                p=psutil.Process(pid);mem=p.memory_info();assert p.create_time()==identity[str(pid)]['createdUnix'];vals[str(pid)]={'privateBytes':mem.private,'workingSetBytes':mem.wset}
            points.append({'elapsedSec':round(time.monotonic()-start,3),'perPid':vals,'total':{k:sum(v[k] for v in vals.values()) for k in ('privateBytes','workingSetBytes')}})
            if n!=8:time.sleep(.25)
        def summary(objs):return {k:{'min':min(q[k] for q in objs),'median':statistics.median(q[k] for q in objs),'max':max(q[k] for q in objs)} for k in ('privateBytes','workingSetBytes')}
        data={'method':'Win32 GetProcessMemoryInfo(PrivateUsage,WorkingSetSize) via psutil; membership from JobObjectBasicProcessIdList; ToolHelp + mapped files; process working sets non-exclusive','identity':identity,'modules':mods,'points':points,'byPid':{str(p):summary([pt['perPid'][str(p)] for pt in points]) for p in ids},'simultaneousTotal':summary([pt['total'] for pt in points])}
        self.report['samples'][stage]=data;return data
    def mini(self,pid):
        assert pid in self.ids();out=[]
        @WNDPROC
        def walk(h,_):
            owner=D();wpid(h,B(owner));s=C.create_unicode_buffer(180)
            if owner.value==pid and klass(h,s,180) and s.value=='DeltaNFD.FrameMini.Window.v1':out.append(int(h))
            return True
        ck(enumDesk(self.desktop,walk,0));return out
    def controls(self,h,pid):
        assert pid in self.ids() and h in self.mini(pid);ans={};
        for label,i in (('status',1001),('switch',1002)):
            w=ck(child(h,i));owner=D();wpid(w,B(owner));assert owner.value==pid;s=C.create_unicode_buffer(1024);ret=S();ck(send(w,0xD,len(s),C.cast(s,P),2,1500,B(ret)));c=C.create_unicode_buffer(180);klass(w,c,180);ans[label]={'text':s.value,'class':c.value,'visible':bool(visible(w)),'enabled':bool(enabled(w)),'hwnd':int(w)}
        return ans
    def actuate(self,h,pid,mode):
        assert pid in self.ids() and h in self.mini(pid);c=self.controls(h,pid);assert visible(h) and c['switch']['visible'] and c['switch']['enabled'];target=h if mode=='x' else c['switch']['hwnd'];msg=0x10 if mode=='x' else 0xf5;ck(post(target,msg,0,0));ck(post(target,msg,0,0));self.report['actions'].append({'ownedPid':pid,'verifiedHwnd':h,'before':c,'twoPosted':hex(msg)})
    def shutdown(self):
        self.report['liveAtCleanup']=self.ids();self.report['trace']=self.rows();self.report['errors']=self.errors()
        for h in self.handles.values():ck(close(h))
        if self.job:ck(close(self.job));self.job=None
        for h in self.pis.values():ck(close(h))
        if self.desktop:ck(attach(self.priorThreadDesk));self.report['desktopReleased']=bool(dclose(self.desktop));self.desktop=None
        (self.run/'measurement.json').write_text(json.dumps(self.report,indent=2,ensure_ascii=False)+'\n',encoding='utf-8');return self.report
