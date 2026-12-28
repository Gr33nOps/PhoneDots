# PhoneDots on Linux

Tested on Ubuntu 24.04 (X11 and Wayland) and Linux Mint 22.3. Needs a 64-bit Intel or AMD PC.

## Ubuntu, Mint, Debian

    sudo apt install ./phonedots_1.0.0_amd64.deb

Remove it with `sudo apt remove phonedots`.

## Other distributions

    tar xzf phonedots-1.0.0-linux-x64.tar.gz
    cd phonedots-1.0.0
    ./install.sh

No root needed. Remove it with `./install.sh remove`.

## Use

Open PhoneDots from the applications menu and add your phone. In Discord, OBS or a browser, pick the microphone called **PhoneDots**. It is there while PhoneDots is open.

The real voices (Woman, Man and so on) need a graphics card with Vulkan. Everything else runs without one.

To build it yourself, see [building.md](building.md).
