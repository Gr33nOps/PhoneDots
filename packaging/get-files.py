"""Fetches the voice models and native libraries that are too large for Git: python packaging/get-files.py"""
import hashlib
import sys
import urllib.request
import zipfile
from pathlib import Path

URL = "https://github.com/Gr33nOps/PhoneDots/releases/download/v1.0.0/PhoneDots-build-files.zip"
SHA256 = "f3646d21cb667dbd1bf2e83d8a5a0e0963e0f691cef456211ea0e445b2bf6990"

root = Path(__file__).resolve().parent.parent
target = root / "build" / "PhoneDots-build-files.zip"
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
print("Done: app/voices and app/native")
