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
- **Calls on the phone:** another phone's calls, Discord and voice messages hear your voice from the PC, with the voice changer if you like. You can also hear those calls on the PC.
- **The PC's own mic,** if you don't want to use a phone as the mic.
- **Several phones at once,** as mics, as speakers, or both.
- **Cleaner sound:** noise removal, echo removal, noise gate, boost and push to talk.
- **Voice changer:** speak as a woman, a man or a child. There are also four effects.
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
Get-FileHash .\PhoneDots-1.5.0-windows-x64-setup.exe
```

Linux steps are in [docs/linux.md](docs/linux.md).

## Connect your phone

The mic needs Android 11 or newer.

1. On the phone, open **Settings > About phone** and tap **Build number** seven times. This shows the Developer options.
2. In **Developer options**, turn on **Wireless debugging**. For a cable, turn on **USB debugging** instead.
3. In PhoneDots, choose **Add a phone** and scan the QR code from **Wireless debugging > Pair device with QR code**. With a cable, plug the phone in and choose **USB**.
4. Press **Connect**.
5. In Discord or any other program, pick the microphone **CABLE Output** on Windows, or **PhoneDots** on Linux.

## Use your PC's voice in calls on a phone

1. Connect the phone as above. It needs Android 10 or newer.
2. In **Phones**, choose the mic you speak into: another phone or **This PC**.
3. Press the phone button next to the phone you call with. Its apps now hear you through the PC instead of their own mic. Press it again to give them the mic back.

**Call sound** sets whether you hear the call on the phone or on the PC.

## Shortcuts

| Keys | Action |
| --- | --- |
| Ctrl + Shift + M | Mute or unmute the mic |
| Ctrl + Shift + Alt + M | Mute or unmute the speaker |

## Good to know

- Everything stays between your phone and your PC. There is no account.
- Wireless debugging lets paired computers control the phone. Pair only your own PC, and turn it off when you don't need it.
- Woman, Man and Child change the pitch and size of your own voice. They work in any language, add less than a tenth of a second and hardly use the processor. Use them responsibly, and don't pretend to be someone else.
- Bluetooth headphones on the phone add their own delay.

## Build

See [docs/building.md](docs/building.md).

## Licence

PhoneDots is [MIT](LICENSE) licensed. It is built on [scrcpy](https://github.com/Genymobile/scrcpy), [Avalonia](https://github.com/AvaloniaUI/Avalonia), [DeepFilterNet](https://github.com/Rikorose/DeepFilterNet) and other open-source projects, listed in [THIRD-PARTY.md](THIRD-PARTY.md).
