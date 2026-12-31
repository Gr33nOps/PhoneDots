"""Fetches the native libraries that are too large for Git: python packaging/get-files.py"""
import hashlib
import sys
import urllib.request
import zipfile
from pathlib import Path

URL = "https://github.com/Gr33nOps/PhoneDots/releases/download/v1.5.0/PhoneDots-build-files-1.5.0.zip"
SHA256 = "5f459a1cb301d3c23e96b9d9af951589042883c1f2b6e34c2ad8bd726ee3a085"

root = Path(__file__).resolve().parent.parent
target = root / "build" / URL.split("/")[-1]
target.parent.mkdir(exist_ok=True)
if not target.exists():
    print("Downloading", URL)
    part = target.with_suffix(".part")
    urllib.request.urlretrieve(URL, part)
    part.replace(target)
with open(target, "rb") as file:
    found = hashlib.file_digest(file, "sha256").hexdigest()
if found != SHA256:
    sys.exit(f"{target} is damaged. Delete it and try again.")
with zipfile.ZipFile(target) as made:
    made.extractall(root / "app")
print("Done: app/native")
