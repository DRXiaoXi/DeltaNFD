"""Rebuild an inert private copy of the previous, reviewed WinUI shell. No product/SDK originals are edited."""
from pathlib import Path
import hashlib, json, shutil, sys

TOOL = Path(__file__).resolve().parent
ROOT = TOOL.parents[3]
QA = ROOT / '_buildcheck/frame-lite-20261202/qa'
OLD = ROOT / '_buildcheck/desk-fold-20261202/qa'
SDK = ROOT / '_buildcheck/desk-p2/visual/fixture/bin/Release/net8.0-windows10.0.19041.0/win-x64'
assert TOOL.parts[-4:] == ('_br222','s','tools','FrameLiteLifecycleChecks') and OLD.is_dir()
F = QA/'f'; R = QA/'r'; F.mkdir(parents=True, exist_ok=True)

def sha(p): return hashlib.sha256(p.read_bytes()).hexdigest()
def put(p, b):
    assert p.resolve().is_relative_to(QA) and (not p.exists() or p.stat().st_nlink == 1), p
    p.parent.mkdir(parents=True, exist_ok=True)
    if isinstance(b,str): b=b.encode('utf-8')
    if not p.exists() or p.read_bytes() != b: p.write_bytes(b)

def prepare():
    linked='--linked' in sys.argv
    if not linked and (QA/'production-linkage.json').is_file(): raise RuntimeError('already advanced to linked stage; use a fresh QA build for an immutable baseline')
    if linked and not (QA/'before-linked'/'source-comparison.json').exists() and (QA/'baseline.json').is_file():
        for n in ('source-comparison.json','r/ShelfOnly.exe','r/ShelfOnly.dll','r/ShelfOnly.pri','r/MainWindow.xbf','r/Pages/FramePage.xbf'):
            put(QA/'before-linked'/n,(QA/n).read_bytes())
    oldsig={}; new={}
    for p in sorted((OLD/'f').rglob('*')):
        rel=p.relative_to(OLD/'f')
        if not p.is_file() or 'obj' in rel.parts or 'bin' in rel.parts: continue
        oldsig[rel.as_posix()]=sha(p); data=p.read_bytes()
        if rel.as_posix() == 'Program.cs':
            t=data.decode('utf-8-sig'); a=t.index('internal static class Program {'); b=t.index('// Only this fixture lifecycle',a)
            assert 'privateDesktop' not in t[a:b] and 'TOOLQA_DESK' in t[a:b] and t.count('await MainWindow.RunCases()') == 1
            data=(t[:a]+t[b:]).replace('await MainWindow.RunCases()', 'await MainWindow.FrameLifeProbeAsync()').replace('Program.Label.Contains("ownwindow")','true').encode()
        if rel.suffix == '.csproj':
            t=data.decode('utf-8-sig'); a=t.index('<SdkPri>'); b=t.index('</SdkPri>',a)
            t=t[:a]+'<SdkPri>'+str(SDK)+'\\'+t[b:]; t=t.replace('</Project>', '<Import Project="FrameLifeSources.targets" Condition="Exists(\'FrameLifeSources.targets\')"/>\n</Project>'); data=t.encode()
        put(F/rel,data); new[rel.as_posix()]=sha(F/rel)
    for name in ('ProbeEntry.cs','ProbeWindow.cs','FrameLifeSources.targets','LinkedPort.cs','InertBackends.cs'):
        p=TOOL/name
        if p.is_file(): put(F/name,p.read_bytes()); new[name]=sha(p)
    put(QA/'global.json',(OLD/'global.json').read_bytes())
    put(QA/'source-comparison.json',json.dumps({'referenceFixture':str(OLD.relative_to(ROOT)),'priorFileSha256':oldsig,'copiedAndAdapterSha256':new,'priorProductionProvenance':str((OLD/'evidence').relative_to(ROOT)), 'referenceScope':'Same accepted full MainWindow/FramePage XAML, same resources, navigation and inert view models. No production app, operational backends or live player stores. No screenshot capture or working-set trim.'},indent=2,ensure_ascii=False))
    if linked:
        from integrate_sources import integrate
        integrate(ROOT,QA,F,TOOL,put,sha)
    print('Isolated sources:',len(new),'prior:',len(oldsig),'linked:',linked)

def stage():
    # Only named, verified QA libraries and their SDK dependencies are eligible. Independent copies, no write-through links.
    src=F/'bin/Release/net8.0-windows10.0.19041.0/win-x64'; assert (src/'ShelfOnly.dll').is_file()
    assert not list((OLD/'r').glob('DeltaNFD*')) and not (OLD/'r/Backends').exists()
    R.mkdir(parents=True,exist_ok=True); count=0
    for p in sorted((OLD/'r').rglob('*')):
        if not p.is_file():continue
        n=p.relative_to(OLD/'r'); q=R/n
        if (src/n).is_file(): continue
        if q.exists(): assert sha(q)==sha(p),q
        else: q.parent.mkdir(parents=True,exist_ok=True); shutil.copyfile(p,q)
        count+=1
    for p in sorted(src.rglob('*')):
        if p.is_file():put(R/p.relative_to(src),p.read_bytes())
    if (F/'FrameLifeSources.targets').exists():
        if (QA/'verified-mini.json').is_file(): rec=json.loads((QA/'verified-mini.json').read_text(encoding='utf-8')); n=(ROOT/rec['source']).resolve(); wanted=rec['sha256'].lower()
        else: n=QA.parent/'native/build-1/DeltaNFD.FrameMini.dll'; wanted='3c7538615f2c8f178f5547bab780f08cbcc8fb5e54456437f3292a5c8c891672'
        assert n.name=='DeltaNFD.FrameMini.dll' and sha(n)==wanted;put(R/n.name,n.read_bytes());assert sha(R/n.name)==wanted
    assert all((R/i).is_file() for i in ('ShelfOnly.exe','ShelfOnly.dll','ShelfOnly.pri','Pages/FramePage.xbf','Microsoft.ui.xaml.dll'))
    print('SDK files:',count,'same-source QA shell:',str(R/'ShelfOnly.exe'))

if __name__=='__main__':
    {'prepare':prepare,'stage':stage}[sys.argv[1]]()
