"""Makes the two Linux downloads, a .deb and a .tar.gz, on any system.

  dotnet publish app/PhoneDots.csproj -c Release -r linux-x64 -o APP
  python packaging/linux/package.py APP SCRCPY OUT

APP is what dotnet published, SCRCPY the unpacked scrcpy release for Linux (github.com/Genymobile/scrcpy).
"""
import gzip, io, os, sys, tarfile, time
from pathlib import Path

VERSION = "1.1.0"
app, scrcpy, out = map(Path, sys.argv[1:4])
here = Path(__file__).parent
root = here.parent.parent
now = int(time.time())
PROGRAMS = {"PhoneDots", "createdump", "scrcpy", "adb", "install.sh"}
SKIP = {"onnxruntime.dll", "onnxruntime.lib", "onnxruntime_providers_shared.dll", "onnxruntime_providers_shared.lib"}  # for Windows

files = {}  # place inside the app's folder -> content or file
for path in sorted(app.rglob("*")):
    if path.is_file() and path.name not in SKIP and path.suffix != ".pdb":
        files[path.relative_to(app).as_posix()] = path
for name in ("scrcpy", "adb", "scrcpy-server"):
    files["tools/" + name] = scrcpy / name
files["tools/LICENSE"] = scrcpy / "LICENSE"
files["LICENSE"] = root / "LICENSE"
files["THIRD-PARTY.md"] = root / "THIRD-PARTY.md"
for path in sorted((root / "licenses").glob("*.txt")):
    files["licenses/" + path.name] = path

desktop = (here / "phonedots.desktop").read_text(encoding="utf-8")
icons = {f"share/icons/hicolor/{size}x{size}/apps/phonedots.png": here / f"phonedots-{size}.png" for size in (48, 128, 256)}


def add(tar, name, content, folders):
    parts = name.split("/")[:-1]
    for i in range(1, len(parts) + 1):
        folder = "/".join(parts[:i])
        if folder in folders or folder == ".":
            continue
        folders.add(folder)
        info = tarfile.TarInfo(folder)
        info.type, info.mode, info.mtime = tarfile.DIRTYPE, 0o755, now
        info.uname = info.gname = "root"
        tar.addfile(info)
    data = content.read_bytes() if isinstance(content, Path) else content.encode()
    info = tarfile.TarInfo(name)
    info.size, info.mtime = len(data), now
    info.mode = 0o755 if parts[-1:] != ["voices"] and name.split("/")[-1] in PROGRAMS | {"postinst", "postrm"} else 0o644
    info.uname = info.gname = "root"
    tar.addfile(info, io.BytesIO(data))
    return len(data)


def link(tar, name, target):
    info = tarfile.TarInfo(name)
    info.type, info.linkname, info.mtime, info.mode = tarfile.SYMTYPE, target, now, 0o777
    info.uname = info.gname = "root"
    tar.addfile(info)


def deb():
    data, folders, size = io.BytesIO(), set(), 0
    with tarfile.open(fileobj=data, mode="w:gz", compresslevel=6, format=tarfile.GNU_FORMAT) as tar:
        for name, content in files.items():
            size += add(tar, "./opt/phonedots/" + name, content, folders)
        add(tar, "./usr/share/applications/phonedots.desktop", desktop.replace("@PROGRAM@", "/opt/phonedots/PhoneDots"), folders)
        for name, content in icons.items():
            add(tar, "./usr/" + name, content, folders)
        add(tar, "./usr/share/doc/phonedots/copyright", files["THIRD-PARTY.md"], folders)
        link(tar, "./usr/bin/phonedots", "/opt/phonedots/PhoneDots")
    control = io.BytesIO()
    with tarfile.open(fileobj=control, mode="w:gz", format=tarfile.GNU_FORMAT) as tar:
        text = (here / "control").read_text(encoding="utf-8").replace("@VERSION@", VERSION).replace("@SIZE@", str(size // 1024))
        add(tar, "./control", text, set())
        add(tar, "./postrm", (here / "postrm").read_text(encoding="utf-8"), set())
    target = out / f"phonedots_{VERSION}_amd64.deb"
    with open(target, "wb") as ar:
        ar.write(b"!<arch>\n")
        for name, content in (("debian-binary", b"2.0\n"), ("control.tar.gz", control.getvalue()), ("data.tar.gz", data.getvalue())):
            ar.write(f"{name:<16}{now:<12}{0:<6}{0:<6}{'100644':<8}{len(content):<10}`\n".encode())
            ar.write(content + (b"\n" if len(content) % 2 else b""))
    return target


def tgz():
    target, folders, top = out / f"phonedots-{VERSION}-linux-x64.tar.gz", set(), f"phonedots-{VERSION}/"
    with tarfile.open(target, mode="w:gz", compresslevel=6, format=tarfile.GNU_FORMAT) as tar:
        add(tar, top + "install.sh", (here / "install.sh").read_text(encoding="utf-8"), folders)
        add(tar, top + "phonedots.desktop", desktop, folders)
        for name, content in icons.items():
            add(tar, top + name, content, folders)
        for name, content in files.items():
            add(tar, top + "app/" + name, content, folders)
    return target


out.mkdir(parents=True, exist_ok=True)
for made in (deb, tgz) if len(sys.argv) < 5 else (deb,):
    path = made()
    print(f"{path}  {path.stat().st_size / 1e6:.0f} MB")
