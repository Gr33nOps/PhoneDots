"""Fetches the voice models and native libraries that are too large for Git: python packaging/get-files.py"""
import hashlib
import sys
import urllib.request
import zipfile
from pathlib import Path

URL = "https://github.com/Gr33nOps/PhoneDots/releases/download/v1.2.0/PhoneDots-build-files-1.2.0.zip"
SHA256 = "7a68634724be7e2bd67d38336e7d7082921092087449e4dcae33d955a884e396"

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
print("Done: app/voices and app/native")
