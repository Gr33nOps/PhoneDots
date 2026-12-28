# Building PhoneDots

You need the .NET 9 SDK or newer and Python 3.

The voice models and two native libraries are too large for Git. Fetch them first (about 340 MB):

    python packaging/get-files.py

## Run it

    dotnet run --project app/PhoneDots.csproj

On Windows it uses the scrcpy from `winget install Genymobile.scrcpy` while you develop.

## Windows downloads

You also need [Inno Setup](https://jrsoftware.org/isinfo.php) and the unpacked Windows release of [scrcpy](https://github.com/Genymobile/scrcpy/releases).

    dotnet publish app/PhoneDots.csproj -c Release -r win-x64 -o build/PhoneDots
    python packaging/windows/package.py build/PhoneDots <scrcpy folder> <path to ISCC.exe> dist

## Linux downloads

These can be made on Windows too. You also need `pip install numpy onnx` and the unpacked Linux release of scrcpy.

    python packaging/linux/voices.py
    dotnet publish app/PhoneDots.csproj -c Release -r linux-x64 -o build/linux
    python packaging/linux/package.py build/linux <scrcpy folder> dist

## The part that runs on the phone

`app/speaker.jar` plays the PC's sound on the phone. It is already built. After changing `phone/Speaker.java`, run `phone/build.sh` (needs a JDK and the Android SDK).

## Folders

| Folder | Holds |
| --- | --- |
| `app` | The app. What differs per system is in `app/platform` |
| `phone` | The part that runs on the phone |
| `packaging` | Scripts for the downloads |
| `brand` | The logo, and the script that draws every icon |
| `licenses` | Licence texts of the projects PhoneDots uses |
