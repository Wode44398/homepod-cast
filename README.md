# HomePod Cast

**English** · [简体中文](README.zh-CN.md)

Stream everything your Windows PC plays to an Apple HomePod, live, over AirPlay 2.

![HomePod Cast](docs/demo.webp)

- **Any sound**: the whole system mix, one output device, or a single app.
- **Low latency**: five presets, from roughly 145 ms to 1 s end to end. Optional calibration uses a microphone to find the lowest setting that works on your network.
- **Lossless**: uncompressed 44.1 kHz / 16-bit PCM.
- **Stays out of the way**: lives in the tray, starts with Windows, reconnects by itself, has a global shortcut.
- **The window is a room**: your speaker sits on a shelf, and the sound is the light on the wall. Left channel warm, right channel cool. Light and dark themes, English and Chinese.

![Light and dark themes](docs/screenshot.png)

## Install

1. Download `HomePodCast-<version>-win-x64.zip` from [Releases](https://github.com/Wode44398/homepod-cast/releases/latest), unzip it anywhere and run `HomePodCast.exe`. The .NET runtime is included.
2. In the Home app, open the HomePod's settings and set speaker access to **Everyone** or **Anyone on the Same Network**.
3. Pick the speaker on the shelf.

The app is not code-signed, so Windows SmartScreen may warn you the first time.

**Requirements**: 64-bit Windows 10 or 11 with the [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (part of Windows 11), and the PC and HomePod on the same network. Capturing a single app needs a recent Windows version.

**Not supported**: multi-room sync, password-protected speakers, AirPlay 1 devices, video. Streaming has been verified on a HomePod (2nd generation); other AirPlay 2 receivers are listed but untested.

## Build

Needs the .NET 10 SDK.

```
dotnet build HomePodCast.slnx
dotnet test HomePodCast.slnx
dotnet run --project src/HomePodCast.App -- --ui-demo   # the UI with fake speakers
```

The built page is checked in, so Node is not required. Protocol notes, measurements and design rules (in Chinese) start at [docs/development.md](docs/development.md).

## Credits

The AirPlay 2 implementation was checked against [pyatv](https://github.com/postlund/pyatv). Some UI controls come from [bridge](https://github.com/Wode44398/bridge). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## License

[MIT](LICENSE). Third-party parts keep their own licenses, listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Apple's symbols, trademarks and product designs are not covered.

Unofficial project, not affiliated with or endorsed by Apple Inc. Apple, HomePod, AirPlay and Apple TV are trademarks of Apple Inc.
