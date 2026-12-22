"""Linux release builder. Use a local Unix filesystem for all symlinks and app signing."""
import argparse
import ctypes as ct
import hashlib
import json
import os
from pathlib import Path
import plistlib
import shutil
import stat
import struct
import subprocess
import tarfile
import tempfile
import zipfile

src = Path(__file__).resolve().parent
repo = src.parent
output = repo / "release" / "unix"
output.mkdir(parents=True, exist_ok=True)
cache = Path(os.environ.get("COROXY_BUILD", Path.home()/".cache"/"coroxy-build")).resolve()
cache.mkdir(mode=0o700, parents=True, exist_ok=True)
scratch = tempfile.TemporaryDirectory(prefix="build-", dir=cache)
work = Path(scratch.name)
runtime = {
    "linux-x64": ("12.3.2", "linux-x86_64", "76d44fbaaf15eeedad04477e768de6e13053ce03ca137be9676c1a90d80e4042"),
    "linux-arm64": ("12.3.2", "linux-aarch64", "5fb889f1366628d15ebbdfd713a82548fa76a2e94cc4e64dcb41b76dea1148a3"),
    "osx-arm64": ("12.3.2", "macos-arm64", "4ed01ce49be12ba56c0f07f209fd720bfaeab97309e8567709b02078b2971bd8"),
    # Upstream discontinued Intel macOS binaries after 12.3.1.
    "osx-x64": ("12.3.1", "macos-x86_64", "f4cf5e563e7068af297a27be97686f58917760d3c0dcc6a997ca83f6f5ffb3db"),
}


def sha(path):
    with path.open("rb") as fp:
        return hashlib.file_digest(fp, "sha256").hexdigest()


def fetched(name, url, checksum):
    path = cache/"downloads"/name
    path.parent.mkdir(exist_ok=True)
    if not path.exists():
        subprocess.run(["curl", "-fsSL", "--retry", "3", url, "-o", str(path)], check=True)
    if sha(path) != checksum:
        raise ValueError("Unexpected digest for "+name)
    return path


def icon_svg(size):
    """Draw the dashboard mark for both the Linux launcher and the macOS icon set."""
    return (
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 128 128">\n'
        '  <rect x="7" y="7" width="114" height="114" rx="27" fill="#11263B"/>\n'
        '  <path d="M87 38A36 36 0 1 0 87 90M65 64H101" fill="none" stroke="#65DFC2" stroke-linecap="round" stroke-width="12"/>\n'
        '</svg>\n'
    ).encode("ascii")


def icon_png(size):
    # Rasterize the same vector application icon used by the Linux desktop entry.
    rsvg = ct.CDLL("librsvg-2.so.2")
    cairo = ct.CDLL("libcairo.so.2")
    rsvg.rsvg_handle_new_from_data.restype = ct.c_void_p
    cairo.cairo_image_surface_create.restype = ct.c_void_p
    cairo.cairo_create.restype = ct.c_void_p
    svg = icon_svg(size)
    handle = ct.c_void_p(rsvg.rsvg_handle_new_from_data(svg,ct.c_size_t(len(svg)),None))
    surface = ct.c_void_p(cairo.cairo_image_surface_create(0,size,size))
    context = ct.c_void_p(cairo.cairo_create(surface))
    path = work/"icon.png"
    if not rsvg.rsvg_handle_render_cairo(handle,context) or cairo.cairo_surface_write_to_png(surface,os.fsencode(path)):
        raise RuntimeError("icon")
    cairo.cairo_destroy(context)
    cairo.cairo_surface_destroy(surface)
    rsvg.g_object_unref(handle)
    return path.read_bytes()


def make_icns(dest):
    chunks = []
    for kind, size in [(b"icp4",16),(b"icp5",32),(b"icp6",64),(b"ic07",128),
                       (b"ic08",256),(b"ic09",512),(b"ic10",1024)]:
        data = icon_png(size)
        chunks.append(struct.pack(">4sI",kind,len(data)+8)+data)
    data = b"".join(chunks)
    dest.write_bytes(struct.pack(">4sI",b"icns",len(data)+8)+data)


def copy_file(origin, dest):
    dest.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(origin, dest)
    dest.chmod(0o644)


def resources(base, rid):
    for name in ["monitor/relay.py", "probe/forward_events.py"]:
        copy_file(repo/name,base/name)
    copy_file(src/"access.py",base/"monitor/access.py")
    if (src/"GUIDE.md").is_file():
        copy_file(src/"GUIDE.md",base/"GUIDE.md")
    notices = base/"notices"
    copy_file(repo/"LICENSE", notices/"Coroxy.txt")
    copy_file(repo/"THIRD_PARTY_NOTICES.md", notices/"README.txt")
    for item in json.loads((repo/"build-notices.json").read_text(encoding="utf-8")):
        path = repo/item["path"]
        if not path.is_file():
            url = "https://raw.githubusercontent.com/"+item["upstream"]
            path = fetched(path.name,url,item["sha256"])
        elif sha(path) != item["sha256"]:
            raise ValueError("Unexpected digest for "+path.name)
        copy_file(path,notices/path.name)
    copy_file(font_license,notices/"NotoSansKR-LICENSE.txt")
    for path in (packages/("microsoft.netcore.app.runtime."+rid)).glob("*/*.TXT"):
        copy_file(path,notices/("dotnet-"+path.name))
    copy_file(src/"packages.lock.json",notices/"nuget-packages.json")


def write_zip(app, path):
    with zipfile.ZipFile(path,"w",zipfile.ZIP_DEFLATED,compresslevel=4) as out:
        for item in sorted(app.rglob("*")):
            rel = str(item.relative_to(app.parent))
            if item.is_symlink():
                target = os.readlink(item)
                if os.path.isabs(target) or not item.resolve().is_relative_to(app):
                    raise ValueError("unexpected external symlink")
                info = zipfile.ZipInfo(rel)
                info.create_system = 3
                info.external_attr = (stat.S_IFLNK|0o777)<<16
                out.writestr(info,target)
            elif item.is_file():
                out.write(item,rel)
            elif item.is_dir():
                out.write(item,rel+"/")


def verify_local_signature(contents):
    # rcodesign verify expects CMS, which ad-hoc signatures do not carry.
    # Check the executable pages, Info.plist and CodeResources against the CodeDirectory.
    exe=contents/"MacOS/Coroxy"
    directory=subprocess.check_output([signer,"extract","code-directory-raw",exe])
    magic, size, version, flags, offset, ident, special, count, extent, width, digest, _, shift=struct.unpack_from(">9I4B",directory)
    assert magic==0xfade0c02 and flags & 2 and width==32 and digest==2 and special>=3
    assert directory[ident:].split(b"\0",1)[0]==b"local.coroxy.desktop"
    hashes=bytes.fromhex(subprocess.check_output([signer,"compute-code-hashes",exe],text=True))
    assert len(hashes)==count*width and directory[offset:offset+len(hashes)]==hashes
    for slot, path in [(1,"Info.plist"),(3,"_CodeSignature/CodeResources")]:
        at=offset-slot*width
        assert directory[at:at+width].hex()==sha(contents/path)
    print("verified ad hoc CodeDirectory",count,"pages",flush=True)


def bundle(rid, publish):
    version, platform, checksum = runtime[rid]
    file = f"mitmproxy-{version}-{platform}.tar.gz"
    archive = fetched(file, f"https://downloads.mitmproxy.org/{version}/{file}", checksum)
    stage = work/rid
    stage.mkdir()
    if rid.startswith("linux"):
        arch = "amd64" if rid=="linux-x64" else "arm64"
        base = stage/"opt/coroxy"
        shutil.copytree(publish,base)
        resources(base,rid)
        with tarfile.open(archive) as t:
            t.extract("mitmdump",path=base/"runtime",filter="data")
        (base/"runtime/mitmdump").chmod(0o755)
        (base/"Coroxy").chmod(0o755)
        (stage/"usr/bin").mkdir(parents=True)
        (stage/"usr/bin/coroxy").symlink_to("/opt/coroxy/Coroxy")
        icon = stage/"usr/share/icons/hicolor/scalable/apps/coroxy.svg"
        icon.parent.mkdir(parents=True)
        icon.write_bytes(icon_svg(1024))
        apps = stage/"usr/share/applications"
        apps.mkdir(parents=True)
        (apps/"coroxy.desktop").write_text("[Desktop Entry]\nType=Application\nName=Coroxy\nComment=ChatGPT and Codex usage monitor\nExec=/opt/coroxy/Coroxy\nIcon=coroxy\nTerminal=false\nCategories=Utility;Development;\n")
        (stage/"DEBIAN").mkdir()
        (stage/"DEBIAN/control").write_text(
            "Package: coroxy\nVersion: 2.2.2-1\nSection: utils\nPriority: optional\nArchitecture: "+arch+"\n"
            "Maintainer: Coroxy Project <coroxy@localhost>\n"
            "Depends: libc6 (>= 2.35), libstdc++6, libgcc-s1, libsqlite3-0, libfontconfig1, libx11-6, libice6, libsm6, libxext6, libxi6, libxrandr2, libxcursor1, libxrender1, libxfixes3, libdbus-1-3, libssl3 | libssl3t64, libicu70 | libicu74 | libicu76 | libicu78, zlib1g, ca-certificates\n"
            "Description: Coroxy local ChatGPT and Codex monitor\n Desktop dashboard and per-user relay with embedded .NET and mitmdump.\n")
        name="coroxy_2.2.2-1_"+arch+".deb"
        subprocess.run(["dpkg-deb","--root-owner-group","-Zzstd","-z7","--build",stage,work/name],check=True)
    else:
        app = stage/"Coroxy.app"
        contents = app/"Contents"
        base = contents/"MacOS"
        shutil.copytree(publish,base)
        (base/"Coroxy").chmod(0o755)
        resources(contents/"Resources",rid)
        make_icns(contents/"Resources/Coroxy.icns")
        (contents/"Info.plist").write_bytes(plistlib.dumps({
            "CFBundleName":"Coroxy","CFBundleDisplayName":"Coroxy","CFBundleExecutable":"Coroxy",
            "CFBundleIdentifier":"local.coroxy.desktop","CFBundleVersion":"222","CFBundleShortVersionString":"2.2.2",
            "CFBundlePackageType":"APPL","CFBundleIconFile":"Coroxy.icns","CFBundleDevelopmentRegion":"ko",
            "NSHighResolutionCapable":True,"LSMinimumSystemVersion":"14.0","NSPrincipalClass":"NSApplication"}))
        with tarfile.open(archive) as t:
            t.extractall(contents/"Resources/Proxy",filter="data")
        helper=contents/"Resources/Proxy/mitmproxy.app/Contents/MacOS/mitmdump"
        before=sha(helper)
        subprocess.run([signer,"sign","--exclude","Contents/Resources/Proxy/**",app],check=True)
        assert sha(helper)==before
        subprocess.run([signer,"verify",helper],check=True)
        verify_local_signature(contents)
        name="Coroxy-2.2.2-macOS-"+("AppleSilicon" if rid=="osx-arm64" else "Intel")+".zip"
        write_zip(app,work/name)
    copy_file(work/name,output/name)
    print(sha(output/name),name,flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--rid",action="append",choices=runtime)
    args=parser.parse_args()
    targets=args.rid or list(runtime)
    packages=Path(os.environ.get("NUGET_PACKAGES",Path.home()/".nuget/packages"))
    root="https://raw.githubusercontent.com/notofonts/noto-cjk/main/Sans/"
    font=fetched("NotoSansKR-Regular.otf",root+"SubsetOTF/KR/NotoSansKR-Regular.otf","69975a0ac8472717870aefeab0a4d52739308d90856b9955313b2ad5e0148d68")
    font_license=fetched("NotoSansKR-LICENSE.txt",root+"LICENSE","6a73f9541c2de74158c0e7cf6b0a58ef774f5a780bf191f2d7ec9cc53efe2bf2")
    if any(r.startswith("osx") for r in targets):
        rc=fetched("rc.tgz","https://github.com/indygreg/apple-platform-rs/releases/download/apple-codesign/0.29.0/apple-codesign-0.29.0-x86_64-unknown-linux-musl.tar.gz","dbe85cedd8ee4217b64e9a0e4c2aef92ab8bcaaa41f20bde99781ff02e600002")
        with tarfile.open(rc) as t:
            member=next(f for f in t if f.name.endswith("/rcodesign") and f.isfile())
            t.extract(member,work,filter="data")
            signer=work/member.name
            signer.chmod(0o755)
    project=work/"src/unix"
    for f in list(src.glob("*.cs"))+[src/"Coroxy.csproj",src/"packages.lock.json"]:
        copy_file(f,project/f.name)
    for f in (repo/"windows").glob("*.cs"):
        copy_file(f,project.parent/"windows"/f.name)
    copy_file(font,project/"Assets/NotoSansKR-Regular.otf")
    (project/"Assets/Coroxy.png").write_bytes(icon_png(64))
    subprocess.run(["dotnet","restore","--locked-mode"],cwd=project,check=True)
    for rid in targets:
        publish=work/"publish"/rid
        flags=["-p:PublishSingleFile=true","-p:EnableSingleFileAnalyzer=false"] if rid.startswith("osx") else []
        subprocess.run(["dotnet","publish","-c","Release","-r",rid,"--self-contained","--no-restore","-o",publish,"-v:q",*flags],cwd=project,check=True)
        bundle(rid,publish)
    if len(targets)==4:
        paths=sorted(list(output.glob("coroxy_2.2.2-1_*.deb"))+list(output.glob("Coroxy-2.2.2-macOS-*.zip")))
        (output/"SHA256SUMS").write_text("".join(sha(p)+"  "+p.name+"\n" for p in paths))
