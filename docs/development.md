# HomePod Cast 开发说明

把 Windows 上的声音（系统混音 / 指定设备 / 指定应用）实时推流到 Apple HomePod。
完整桌面 UI + 最小化到系统托盘 + 可调延迟 + 无损音质（裸 PCM 44.1kHz/16bit）。

AirPlay 2 协议为自写实现，**已在真机 HomePod 二代上逐字节验证**
（29 个会话 + 8 组 A/B 对照 + 300 轮配对压测，见 `research/probe-realdevice.md`）。

## 快速开始

```bash
./dn.sh build HomePodCast.slnx          # 构建（Git Bash）
./dn.sh test HomePodCast.slnx           # 全部测试
./dn.sh run --project src/HomePodCast.App   # 跑起来
```

PowerShell 用 `.\build.ps1 build HomePodCast.slnx`。
本机 PATH 上的 `dotnet` 是 6.0.417，编不动 net10.0；两个包装脚本都固定指向用户目录的
10.0.400 SDK。

多人/多进程同时构建时给每个人一个独立产物目录，避免抢 `obj/bin`：

```bash
./dn.sh build HomePodCast.slnx --artifacts-path .artifacts/<名字>
```

## 使用前提

1. **HomePod 必须允许第三方连接**：家庭 App → 长按 HomePod → 设置 →「允许扬声器访问」
   设为「所有人」或「同一网络中的任何人」。设成「仅限家庭成员」时协议上就不允许连
   （TXT 里 `acl=1`，App 会把这台设备整行置灰并给出改法）。
2. 设备**不能设密码**（v1 未实现密码配对）。
3. 电脑与 HomePod 在同一局域网。

## 结构

```
src/HomePodCast.Core     AirPlay 2 协议栈 + mDNS 发现（net10.0，不依赖 Windows，可单测）
  Crypto/                TLV8 / HKDF-SHA512 / ChaCha20-Poly1305 / SRP-6a
  Protocol/              bplist / HAP 封帧 / RTSP / 瞬态配对 / 事件通道 / 包结构 /
                         时序 / TimingServer / SyncSender / AudioSender / RaopSession
  Discovery/             mDNS 浏览器（自写，含名字压缩指针与多网卡）+ TXT 解析
src/HomePodCast.Audio    Windows 音频（net10.0-windows）
  Capture/               WASAPI loopback + 进程 loopback + 端点/会话枚举 + 设备变化监听
  Dsp/                   下混 / Kaiser 多相重采样 / 抖动 / 漂移 PI 环 / 电平表 / 管线
src/HomePodCast.App      WPF 外壳 + 托盘 + 组合根（窗口里是 WebView2，页面见下）
src/HomePodCast.Web      界面（Svelte 5）。node build.mjs 打成单文件 dist/index.html，入库并嵌进 exe；
                         直接用浏览器打开就接假后端，地址栏参数见 src/lib/mock.js
tests/                   xUnit：RFC 向量、真机抓包、逐字节包布局、DSP 客观指标
tools/probe/             Python 真机协议探针（协议事实的来源）
tools/capture-probe/     采集手动验证台（interop 自检 + 真采集测量）
tools/icons/             图标生成脚本（可复现）
tools/social/            说明页动图（record.py）与分享封面（cover.py）
tools/render/            界面与图标里的设备实物：Blender 脚本 + 并行渲染 render.ps1 + 打包 pack.py
docs/                    规格与调研，见下
```

> 公开仓库不含真机抓包（`tools/probe/captures/`）：里面有设备标识。文档和测试里的设备 ID、公钥、IP 都是替换过的假值。
> 重新打包页面需要公开的 [bridge](https://github.com/Wode44398/bridge) 仓库（用到它的 `web/`），克隆到本仓库旁边并装好依赖，或用 `BRIDGE_WEB` 指过去。

## 文档

| 文件 | 作用 |
|---|---|
| `research/probe-realdevice.md` | **协议的唯一依据**。真机验证的事实表，推翻了此前多处说法 |
| `research/pyatv-authoritative-corrections.md` | 以 pyatv 源码逐条核对老规格的修正表 |
| `research/latency-budget.md` | 延迟账本。结论：97% 的延迟是一个我们自己选的常量 |
| `research/latency-negative-lead.md` | 把延迟压到 150 ms 级的做法与真机实测（负提前量、音量补偿、采集路径对比） |
| `research/audio-dsp-chain-*.md` | 重采样 / 抖动 / 漂移的算法规格 |
| `research/windows-audio-capture.md` | WASAPI 采集方案（含本机实测数字） |
| `research/desktop-shell-wpf.md` | WPF 外壳 / 托盘 / Mica 的 API 核对 |
| `ui-spec.md` | 界面与交互规格 |
| `integration-checklist.md` | 收编检查清单：全部「静默失败」坑的可勾验条目 |

## 界面的设计约定

窗口是一个房间：搁板上摆着设备实物，声音是照在墙上的光。

- **颜色只在有声音时出现**：左声道暖（`--lch`）、右声道冷（`--rch`）。墙上的光、机身的轮廓光、触控面的灯、
  搁板前沿的电平表都读同一份电平（`lib/level.js`）；墙上每一点画的是「离音箱越远、越早之前」的响度。
- **搁板前沿就是电平表**，从正中往两边走，刻度 −60…0 dB。
- **舞台高度 = 窗口高 − 控制台实际高度**（`lib/stage.svelte.js`）：下面多出一行，上面自己让位。
- 设备按真实比例渲染，深色界面用午夜色机身、浅色界面用白色机身；受光单独一层，由界面按响度染色。

## 中英文

界面固定文字在 `Strings.*.xaml` 和页面的 `i18n.js`；代码里拼的句子（报错、事件日志、诊断报告）一律写成 `Msg.T(中文, 英文)`。
漏配的由 `EnglishMessagesTests` 扫源码拦下，`--selfcheck` 在英文模式下真跑一遍，`tools/i18n/check_ui.py <exe>` 逐屏核对页面。

## 延迟校准

推流中点「延迟」旁边的「自动校准」：用麦克风听 HomePod 放的短音，找出这台设备、这个网络下能用的最低提前量，再重排五档。
做法、边界和参数见 `calibration.md`（Codex 1.1 预览版收编；其中「独立的设置目录」一条已不适用，现在和主程序共用）。

## 几条不能忘的结论

这些都是抄错了**不会报任何错**、只在真机上表现为莫名症状的坑。完整清单见
`integration-checklist.md`。

- **HKDF 的 IKM 是 SRP 会话密钥 K 的 64 字节原始摘要**，不是它的 hex ASCII。
  抄错时设备在收到第一个加密帧就关掉 TCP。
- **SRP 的 A：上线什么字节、哈希就用什么字节**。Apple 的服务器拿收到的字节串原样算 M1，
  不做规范化。383/383 与 384/384 都行，混用约 1/256 会话必失败。
- **timing 请求的 `[1]` 是 `0xD2`**（老规格写 0x52）。判定要用 `data[1] & 0x7F == 0x52`。
- **"连上 30 秒被掐"的真凶是事件通道没应答**，与 `shk` 无关。读线程是强制的。
- **`shk` 必须恰好 32 字节**；HKDF 一次要 64 就得截。送 64 字节会"连上但没声音"。
- **重传请求是 8 字节，`lost_seq` 在偏移 4**（老规格写偏移 2）。
- **sync 包的 NTP 字段用 `ts2ntp(head_ts)`**，不是墙钟。
- **RTP 时间轴锚点必须在发第一个音频包那一刻才取**，不能停在建会话时。
- **`initialVolume` 是 dBFS**（真机 −15.0），不是 0..1 的比例。
- **端到端延迟 = 缓冲提前量 + 设备固定约 270 ms**，而提前量**可以是负数**：HomePod 照样播
  「声明的播放时刻已经过去」的帧，直到提前量低于约 −160 ms 才开始断音。所以延迟档定义成
  提前量（`LatencyPresets`）：−125 / −75 / 0 / +250 / +750 ms，对应端到端约
  145 / 195 / 270 / 520 / 1020 ms。老版本的最低档（声明 latency=11025）实测是 560~580 ms。
  做法、实测表和测量方法见 `research/latency-negative-lead.md`。
- **声学延迟测量用「突发噪声 + 起点对表」**（`--latency-test`）：120 ms 的噪声突发、间隔随机，
  逐个突发比参考 loopback 与麦克风的起点。蓝牙耳机的通话麦克风上包络互相关不可靠（会锁到假峰）；
  音乐有周期性也会造假峰。量到的绝对值含麦克风自身延迟（HDB 630 约 55 ms），档与档之间的差是准的。
- **端点 loopback 被 Windows 主音量削，削的量与主音量的 dB 值逐档相等**，乘回去即可
  （`WasapiLoopbackCapture` 的音量补偿，实测误差 0.00~0.01 dB，拉到 0% 也补得回来）；
  **静音不影响 loopback**。进程 loopback 天生在主音量之前，但比端点 loopback 晚 32~37 ms 才交付。
- **拆会话不能堵在 UDP 的 Receive 上**：重传监听线程先 Poll 再 Receive，否则 Dispose 白等 2 秒，
  断开 / 切延迟档 / 停了再开 / 断线恢复每次都多 2 秒没声音。
- **HomePod 对"音频能不能解密"零反馈**：用错的 shk 推 50 秒，设备照样保持会话、
  照发 timing、照请求重传。**协议层面不存在"有没有声音"的自检手段**，验收只能靠耳朵
  或与 `tools/probe/captures/20260906-231900-REFERENCE/` 的参考抓包逐字节比对。

## 已知环境问题

**窗口一片空白**：系统里装了虚拟显示适配器（向日葵、GameViewer 这类远程控制/串流软件的
Indirect Display Driver）时，WPF 的硬件呈现路径会失效 —— 而 `RenderCapability.Tier` 仍报
全硬件、WPF 自己不降级。App 会在首帧后自检并自动切软件渲染（设置页也有手动开关）。
排障用环境变量：`HOMEPODCAST_SOFTWARE_RENDER=1`、`HOMEPODCAST_NO_BACKDROP=1`。

## v1 不做

多房间同步（要 PTP）、视频投屏、AirPlay 1 老设备、HomePod 密码配对、
ALAC（AirPlay 2 直接吃裸 PCM，裸 PCM 本来就是无损）。
