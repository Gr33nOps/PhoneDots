<img src="brand/logo.svg" width="96" alt="PhoneDots logo: a phone with seven dots">

# PhoneDots

PhoneDots turns your Android phone into a microphone and a speaker for your PC. It runs on Windows and Linux, over Wi-Fi or USB. You don't install anything on the phone.

[![Latest release](https://img.shields.io/github/v/release/Gr33nOps/PhoneDots?label=release&color=5A88B4)](https://github.com/Gr33nOps/PhoneDots/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-555)](LICENSE)

**[Download for Windows or Linux](https://github.com/Gr33nOps/PhoneDots/releases/latest)**

<img src="docs/images/themes.png" alt="The PhoneDots window in four different looks">

## What it does

- **Mic:** Discord, OBS, games and browsers hear your phone as a normal microphone.
- **Speaker:** your PC's sound plays on the phone, either everything or one program.
- **Several phones at once,** as mics, as speakers, or both.
- **Cleaner sound:** noise removal, echo removal, noise gate, boost and push to talk.
- **Voice changer:** speak as a young woman, a woman, a young man, a man or a child, in any language. There are also four effects.
- **Recording** of the mic or the PC's sound, as MP3.
- **Your own look:** colours, wallpaper, shapes, fonts, layout and three window sizes.

<p>
  <img src="docs/images/look.png" width="62%" alt="The Look panel with themes and colour settings">
  <img src="docs/images/voices.png" width="33.5%" alt="The list of voices">
</p>

## Install

| System | File |
| --- | --- |
| Windows 10 or 11 | `PhoneDots-<version>-windows-x64-setup.exe` |
| Windows, without installing | `PhoneDots-<version>-windows-x64.zip` |
| Ubuntu, Mint, Debian | `phonedots_<version>_amd64.deb` |
| Other Linux distributions | `phonedots-<version>-linux-x64.tar.gz` |

**On Windows, the mic also needs [VB-Cable](https://vb-audio.com/Cable/),** a free virtual audio cable. Install it and restart the PC. The speaker works without it.

The Windows files are not code-signed, so Windows may warn about an unknown publisher. To check a download, compare it with `SHA256SUMS.txt` in the release:

```powershell
Get-FileHash .\PhoneDots-1.2.0-windows-x64-setup.exe
```

Linux steps are in [docs/linux.md](docs/linux.md).

## Connect your phone

The mic needs Android 11 or newer.

1. On the phone, open **Settings > About phone** and tap **Build number** seven times. This shows the Developer options.
2. In **Developer options**, turn on **Wireless debugging**. For a cable, turn on **USB debugging** instead.
3. In PhoneDots, choose **Add a phone** and scan the QR code from **Wireless debugging > Pair device with QR code**. With a cable, plug the phone in and choose **USB**.
4. Press **Connect**.
5. In Discord or any other program, pick the microphone **CABLE Output** on Windows, or **PhoneDots** on Linux.

## Shortcuts

| Keys | Action |
| --- | --- |
| Ctrl + Shift + M | Mute or unmute the mic |
| Ctrl + Shift + Alt + M | Mute or unmute the speaker |

## Good to know

- Everything stays between your phone and your PC. There is no account.
- Wireless debugging lets paired computers control the phone. Pair only your own PC, and turn it off when you don't need it.
- The five real voices run on the processor and add about a third of a second of delay. They were tested in English, Urdu and Hindi. Use them responsibly, and don't pretend to be someone else.
- Bluetooth headphones on the phone add their own delay.

## Build

See [docs/building.md](docs/building.md).

## Licence

PhoneDots is [MIT](LICENSE) licensed. It is built on [scrcpy](https://github.com/Genymobile/scrcpy), [Avalonia](https://github.com/AvaloniaUI/Avalonia), [DeepFilterNet](https://github.com/Rikorose/DeepFilterNet), [RVC](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI) and other open-source projects, listed in [THIRD-PARTY.md](THIRD-PARTY.md).
