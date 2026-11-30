"""Fail closed on historical DirectX redistributable bytes in public build inputs/layouts.
No downloads, execution, extraction, deletion, or changes to an installed application.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import stat

ORIGINAL = (100275120, "053f76dcbb28802e23341b6a787e3b0791c0fa5c8d4d011b1044172dbf89c73b")
MANIFEST = "6ef193bd7cd211c4b134bb77cffac048035b688de0ff974566c516f675f691f6"
TOOL = "Tools/DirectXMediaImport.exe"
GUIDE = "Tools/DirectXMediaImport.md"
INDEX = "Tools/directx-payload-manifest.json"


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def check_layout(repo, directory, public_source=False):
    raw = (repo / "installer/directx-payload-manifest.json").read_bytes()
    if hashlib.sha256(raw.replace(b"\r\n", b"\n")).hexdigest() != MANIFEST:
        raise ValueError("Unreviewed DirectX import manifest")
    metadata = json.loads(raw)
    catalog_raw = (repo / "src/DeltaNFD.Execution/Execution/NonCppRuntime.catalog.json").read_bytes()
    if hashlib.sha256(catalog_raw.replace(b"\r\n", b"\n")).hexdigest() != "a984a0273e69e56094f2f5a5389fc5e9560a4d309ded6622113ba0f924f5d39d":
        raise ValueError("Unreviewed DirectX repair catalog or size-based leakage gate")
    cat = json.loads(catalog_raw)["Files"]
    fixed = [f for f in cat if not f["OsManaged"]]
    probes = metadata["Probes"]
    left = {(f["Architecture"], f["Name"].casefold(), f["Sha256"].lower(), f["Version"]) for f in fixed}
    right = {(f["Architecture"], f["Name"].casefold(), f["Sha256"].lower(), f["Version"]) for f in probes}
    members = metadata["Files"]
    if (len(cat), len(fixed), len(left), len(probes), len(members)) != (186, 182, 182, 182, 157) or left != right or metadata["RedistSha256"] != ORIGINAL[1]:
        raise ValueError("DirectX importer catalog differs from the repair backend")
    items = [ORIGINAL] + [(f["Length"], f["Sha256"].lower()) for f in fixed + members]
    hashes = {h for _, h in items}; sizes = {n for n, _ in items}
    bad_names = {"directx_jun2010_redist.exe", "dxsetup.exe"} | {f["Path"].lower() for f in members if f["Path"].lower().endswith(".cab")}
    if not directory.is_dir(): raise ValueError("Missing audit directory: " + str(directory))
    def check_link(p):
        st = p.lstat()
        if stat.S_ISLNK(st.st_mode) or getattr(st, "st_file_attributes", 0) & 0x400:
            raise ValueError("Unexpected audit path link: " + str(p))
        return st
    check_link(directory)
    count = hashes_checked = 0
    for root, dirs, files in os.walk(directory, followlinks=False, onerror=lambda e: (_ for _ in ()).throw(e)):
        for name in dirs + files:
            path = Path(root, name); st = check_link(path)
            if name.lower() in {"directxrepair", "directxrepair_unpacked"} | bad_names:
                raise ValueError("Legacy DirectX media path: " + str(path.relative_to(directory)))
            if stat.S_ISREG(st.st_mode):
                count += 1
                if st.st_size in sizes:
                    hashes_checked += 1
                    if sha(path) in hashes: raise ValueError("Original Microsoft DirectX bytes in " + str(path.relative_to(directory)))
    if not public_source:
        if (directory / INDEX).read_bytes() != raw or sha(directory / GUIDE) != sha(repo / "docs/DirectXMediaImport.md"):
            raise ValueError("Missing or changed offline import instructions/manifest")
        if not (directory / TOOL).is_file(): raise ValueError("Missing local offline importer")
    return {"checkedFiles": count, "matchedSizeFilesHashed": hashes_checked, "catalogDlls": len(fixed), "originalMembers": len(members), "originalExe": 1}


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--repo", type=Path, default=Path(__file__).resolve().parents[1]); ap.add_argument("--layout", type=Path)
    a = ap.parse_args()
    print(json.dumps(check_layout(a.repo, a.layout or a.repo / "src/DeltaNFD/Assets", a.layout is None)))
