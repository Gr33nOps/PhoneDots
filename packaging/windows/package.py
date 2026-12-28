"""Makes the two Windows downloads, an installer and a zip.

  dotnet publish app/PhoneDots.csproj -c Release -r win-x64 -o APP
  python packaging/windows/package.py APP SCRCPY ISCC OUT

APP is what dotnet published, SCRCPY the unpacked scrcpy release for Windows (github.com/Genymobile/scrcpy),
ISCC the compiler of Inno Setup 7 (jrsoftware.org).
"""
import re, shutil, subprocess, sys, zipfile
from pathlib import Path

app, scrcpy, iscc, out = (Path(a).resolve() for a in sys.argv[1:5])
here = Path(__file__).resolve().parent
root = here.parent.parent
version = re.search(r"<Version>(.+?)</Version>", (root / "app/PhoneDots.csproj").read_text(encoding="utf-8"))[1]

(app / "scrcpy").mkdir(exist_ok=True)
for path in scrcpy.iterdir():
    if path.suffix in {".exe", ".dll", ".txt"} or path.name == "scrcpy-server":
        shutil.copy2(path, app / "scrcpy")
shutil.copytree(root / "licenses", app / "licenses", dirs_exist_ok=True)
for name in ("LICENSE", "THIRD-PARTY.md"):
    shutil.copy2(root / name, app)
out.mkdir(parents=True, exist_ok=True)

target = out / f"PhoneDots-{version}-windows-x64.zip"
with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as made:
    for path in sorted(app.rglob("*")):
        if path.is_file():
            made.write(path, "PhoneDots/" + path.relative_to(app).as_posix())
subprocess.run([iscc, "/Qp", f"/DVersion={version}", f"/DSource={app}", f"/DOut={out}", here / "phonedots.iss"], check=True)
for path in sorted(out.glob(f"PhoneDots-{version}-windows*")):
    print(f"{path}  {path.stat().st_size / 1e6:.0f} MB")
