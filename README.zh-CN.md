# HomePod Cast

[English](README.md) · **简体中文**

把 Windows 电脑上的声音，通过 AirPlay 2 实时推流到 Apple HomePod。

![HomePod Cast](docs/demo.webp)

- **音源任选**：整个系统的声音、某个播放设备，或只推某一个应用。
- **低延迟**：五档可选，端到端约 145 毫秒到 1 秒；也可以用麦克风自动校准，找出当前网络下能用的最低档。
- **无损**：未压缩的 44.1 kHz / 16-bit PCM。
- **不打扰**：常驻托盘，可开机启动、断线自动重连，支持全局快捷键。
- **窗口是一个房间**：音箱摆在搁板上，声音是照在墙上的光，左声道暖、右声道冷。深浅两套外观，中英双语。

![深色与浅色外观](docs/screenshot.zh-CN.png)

## 安装

1. 在 [Releases](https://github.com/Wode44398/homepod-cast/releases/latest) 下载 `HomePodCast-<版本>-win-x64.zip`，解压到任意位置，运行 `HomePodCast.exe`。已自带 .NET 运行时。
2. 在「家庭」App 打开 HomePod 的设置，把「允许扬声器访问」设为「所有人」或「同一网络中的任何人」。
3. 在搁板上点选扬声器。

程序没有代码签名，首次运行时 Windows SmartScreen 可能会提示。

**系统要求**：64 位 Windows 10 或 11，装有 [WebView2 运行时](https://developer.microsoft.com/microsoft-edge/webview2/)（Windows 11 自带）；电脑与 HomePod 在同一网络。只推单个应用需要较新的 Windows 版本。

**暂不支持**：多房间同步、设了密码的扬声器、AirPlay 1 设备、视频。推流在 HomePod（第 2 代）上验证过，其他 AirPlay 2 设备能列出来，但没有测试过。

## 构建

需要 .NET 10 SDK。

```
dotnet build HomePodCast.slnx
dotnet test HomePodCast.slnx
dotnet run --project src/HomePodCast.App -- --ui-demo   # 用假设备看界面
```

页面的打包产物已入库，不需要 Node。协议笔记、实测数据和设计约定见 [docs/development.md](docs/development.md)。

## 致谢

AirPlay 2 的实现对照 [pyatv](https://github.com/postlund/pyatv) 核对，部分界面控件来自 [bridge](https://github.com/Wode44398/bridge)，见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 许可证

[MIT](LICENSE)。第三方部分沿用各自的许可证，见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)；Apple 的符号、商标和产品外观不在授权范围内。

本项目为非官方项目，与 Apple Inc. 无关联，也未获其认可。Apple、HomePod、AirPlay、Apple TV 是 Apple Inc. 的商标。
