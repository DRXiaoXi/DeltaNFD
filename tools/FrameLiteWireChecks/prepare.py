"""Build QA-only apphosts offline, in the dedicated evidence directory. Never build or run a product executable."""
from pathlib import Path
import hashlib,json,os,shutil,subprocess,sys,re
from xml.sax.saxutils import escape
HERE=Path(__file__).resolve().parent
DEV=HERE.parents[1]; WS=DEV.parents[1]; BASE=WS/'_buildcheck/frame-lite-20261202/wire'
def sha(p):return hashlib.file_digest(p.open('rb'),'sha256').hexdigest()
def save(p,v):p.write_text(json.dumps(v,ensure_ascii=False,indent=2),encoding='utf8')
def text(p,v):p.write_text(v,encoding='utf8')
def e(p):return escape(str(p),{'"':'&quot;'})
def prep(image,tag):
    if not re.fullmatch(r'[A-Za-z0-9_-]{1,52}',tag):raise ValueError('invalid projection label')
    image=image.resolve(strict=True);root=BASE/tag; root.mkdir(parents=True,exist_ok=False); b=root/'build'; b.mkdir(); temp=b/'temp'; temp.mkdir();(b/'cli').mkdir()
    assert (image/'DeltaNFD.FrameMini.dll').is_file() and (image/'Microsoft.WinUI.dll').is_file()
    ident={}; pidfile=image/'DeltaNFD.dll'; provisional=sha(pidfile); version='0.9600'
    haslocal=(image/'coreclr.dll').exists(); sharedsrc=DEV/'src/DeltaNFD.Shared'; hostsrc=DEV/'src/DeltaNFD.Execution/BackendHost.cs'; shared=image/'DeltaNFD.Shared.dll'; contract=image/'DeltaNFD.Contracts.dll'
    env=os.environ.copy(); env.update({'DOTNET_CLI_HOME':str(b/'cli'),'DOTNET_SKIP_FIRST_TIME_EXPERIENCE':'1','DOTNET_NOLOGO':'1','DOTNET_CLI_TELEMETRY_OPTOUT':'1','DOTNET_GENERATE_ASPNET_CERTIFICATE':'false','DOTNET_ADD_GLOBAL_TOOLS_TO_PATH':'0','MSBUILDDISABLENODEREUSE':'1','NUGET_PACKAGES':os.environ.get('NUGET_PACKAGES',str(Path.home()/'.nuget/packages')),'TEMP':str(temp),'TMP':str(temp)})
    shutil.copyfile(DEV/'global.json',b/'global.json');text(b/'NuGet.Config','<configuration><packageSources><clear/></packageSources></configuration>')
    def cmd(args,label):
        with (b/(label+'.log')).open('w',encoding='utf8') as o:r=subprocess.run(args,cwd=b,env=env,stdout=o,stderr=subprocess.STDOUT,timeout=200)
        if r.returncode:raise RuntimeError(f'{label} failed ({r.returncode}) — {b/(label+".log")}')
    cmd(['dotnet','--info'],'dotnet-info')
    common='<TargetFramework>net8.0-windows</TargetFramework><Platforms>x64</Platforms><PlatformTarget>x64</PlatformTarget><LangVersion>latest</LangVersion><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><EnableDefaultCompileItems>false</EnableDefaultCompileItems><Version>'+version+'</Version><Optimize>true</Optimize><DebugType>none</DebugType><NuGetAudit>false</NuGetAudit><UseSharedCompilation>false</UseSharedCompilation>'
    def refs(names):return ''.join(f'<Reference Include="{p.stem}"><HintPath>{e(p)}</HintPath></Reference>' for p in names)
    def inc(p):return '<Compile Include="'+e(p)+'"/>'
    def build(name,extra,items,library=False):
        d=b/name;d.mkdir();f=d/(name+'.csproj'); text(f,'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'+common+f'<AssemblyName>{name}</AssemblyName>'+('' if library else '<OutputType>WinExe</OutputType><UseAppHost>true</UseAppHost>') +extra+'</PropertyGroup><ItemGroup>'+items+'</ItemGroup></Project>')
        cmd(['dotnet','build',str(f),'-c','Release','--nologo','-p:NuGetAudit=false','--configfile',str(b/'NuGet.Config'),'--output',str(d/'out')],name);return d/'out'
    # Recompile source of the private shared dependency only; the method body change is bound
    # to our own non-product executable, exact marker, unmodified unelevated OS token and isolation checks.
    original=(sharedsrc/'Services/ElevationHelper.cs').read_text(encoding='utf-8-sig'); real='return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);';assert original.count(real)==1
    stub='''var root = AppDataPaths.Root;
            var marker = System.IO.Path.Combine(root, "isolated-test.marker");
            if (!string.Equals(System.IO.Path.GetFileName(Environment.ProcessPath), "FrameLiteWireHost.exe", StringComparison.Ordinal)
                || !root.Contains(@"\\_buildcheck\\frame-lite-20261202\\wire\\", StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParseExact(System.IO.Path.GetFileName(root), "N", out var testId)
                || System.IO.File.ReadAllText(marker) != testId.ToString("D") || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("QA token predicate only for the isolated, unelevated fixture.");
            return true;'''
    st=b/'ElevationHelper.QA.cs';text(st,original.replace(real,stub));srcs=sorted(q for q in sharedsrc.rglob('*.cs') if not {'obj','bin'}.intersection(q.relative_to(sharedsrc).parts) and q.name!='ElevationHelper.cs')
    ivts=''.join('<InternalsVisibleTo Include="'+n+'"/>' for n in ['DeltaNFD','DeltaNFD.Execution','DeltaNFD.Inspection','DeltaNFD.OfflineHelper','BackendSmokeTest','NvDisplayContainerChecks'])
    qa=build('DeltaNFD.Shared','<RootNamespace>DeltaNFD.Shared</RootNamespace><InformationalVersion>Alpha0.96</InformationalVersion>',refs([contract])+''.join(inc(p) for p in srcs)+inc(st)+ivts,True)
    worker=build('FrameLiteInertWorker','',refs([contract,shared])+inc(hostsrc)+inc(HERE/'Worker.cs'))
    host=build('FrameLiteWireHost','',refs([contract,shared])+inc(HERE/'Host.cs'))
    sources={'BackendHost.cs':{'path':str(hostsrc),'sha':sha(hostsrc)},'SharedInputs':{str(p.relative_to(sharedsrc)):sha(p) for p in srcs},'soleSharedSourceReplacement':{'original':sha(sharedsrc/'Services/ElevationHelper.cs'),'qa':sha(st),'path':str(st)},'harness':{p.name:sha(p) for p in HERE.glob('*') if p.is_file()}};save(root/'build-inputs.json',sources)
    # No exe, no production backend/installer/script/plugin tree. Real XAML/WinUI libs are present in
    # both branches (and can genuinely map); no deletion to engineer a zero-module result.
    exact='clretwrc.dll clrgc.dll clrjit.dll communitytoolkit.mvvm.dll coreclr.dll coremessagingxp.dll dcompi.dll directml.dll dwmcorei.dll DwmSceneI.dll dwritecore.dll hostfxr.dll hostpolicy.dll marshal.dll mrm.dll mscordaccore.dll mscordbi.dll mscorlib.dll mscorrc.dll msquic.dll netstandard.dll nvapiwrapper.dll onnxruntime_providers_shared.dll onnxruntime.dll pushnotificationslongrunningtask.proxystub.dll sessionhandleipcproxystub.dll webview2loader.dll windowsbase.dll winrt.runtime.dll winuiedit.dll wuceffectsi.dll zstdsharp.dll DeltaNFD.dll DeltaNFD.FrameMini.dll DeltaNFD.Shared.dll DeltaNFD.Contracts.dll DeltaNFD.Inspection.dll DeltaNFD.UpdateCore.dll DeltaNFD.AgentBridge.dll'
    exact=set(exact.lower().split()); allowed_prefix=('microsoft.','system.','mscordaccore_','api-ms-','ext-ms-','windowsappruntime.','windowsappsdk.')
    dependencies=[]
    for p in image.iterdir():
        n=p.name.lower()
        if not p.is_file():continue
        if n.endswith('.dll'):
            assert n in exact or n.startswith(allowed_prefix), 'Unreviewed DLL '+p.name
            dependencies.append(p)
        elif n.endswith(('.winmd','.pri','.xbf')):dependencies.append(p)
    for variant in ('original','single-probe'):
        d=root/variant;d.mkdir();w=d/'Backends';w.mkdir()
        for p in dependencies:shutil.copyfile(p,d/p.name)
        if variant=='single-probe':shutil.copyfile(qa/'DeltaNFD.Shared.dll',d/'DeltaNFD.Shared.dll')
        for n in ['FrameLiteWireHost.exe','FrameLiteWireHost.dll']:shutil.copyfile(host/n,d/n)
        # For a self-contained projection the QA apphost uses the exact shipped apphost runtime
        # manifests (only renamed); the product EXE is never copied or launched. Otherwise use FDD.
        for suf in ['deps.json','runtimeconfig.json']:
            shutil.copyfile((image/('DeltaNFD.'+suf)) if haslocal else (host/('FrameLiteWireHost.'+suf)),d/('FrameLiteWireHost.'+suf))
        for n in ['FrameLiteInertWorker.dll','FrameLiteInertWorker.deps.json','FrameLiteInertWorker.runtimeconfig.json','DeltaNFD.Contracts.dll','DeltaNFD.Shared.dll']:shutil.copyfile(worker/n,w/n)
        for n in ['DeltaNFD.Backend.CpuFrame.exe','DeltaNFD.Backend.Procman.exe']:shutil.copyfile(worker/'FrameLiteInertWorker.exe',w/n)
        # Pin both worker apphosts and dependencies, host code, product DLL and native miniature window.
        pins=list(w.iterdir())+[d/'FrameLiteWireHost.exe',d/'FrameLiteWireHost.dll',d/'DeltaNFD.dll',d/'DeltaNFD.FrameMini.dll',d/'DeltaNFD.Shared.dll',d/'DeltaNFD.Contracts.dll']
        save(d/'qa-only-stage.json',{str(p.relative_to(d)):sha(p) for p in pins});ident[variant]={p.name:sha(d/p.name) for p in dependencies}
    assert provisional==sha(pidfile)==ident['original']['DeltaNFD.dll']==ident['single-probe']['DeltaNFD.dll']
    variants=[k for k in ident['original'] if ident['original'][k]!=ident['single-probe'][k]];assert variants==['DeltaNFD.Shared.dll'];
    save(root/'projection.json',{'image':str(image),'sha256':provisional,'native':sha(image/'DeltaNFD.FrameMini.dll'),'selfContainedRuntimeManifest':haslocal,'actualProductExeNeverCopied':True,'variantsDifferAmongProductDlls':variants,'files':ident});print(root,flush=True)
if __name__=='__main__':prep(Path(sys.argv[1]),sys.argv[2])
