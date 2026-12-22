// 界面文字。中文按 bridge 的书面语规范写（标签用名词 / 动宾短语，状态用中性术语，默认不配说明小字）。
// 会话状态句、报错、音源格式这类由程序算出来的句子由宿主给（已按语言译好），不在这张表里。
import { S } from './store.svelte.js';

const ZH = {
  'win.settings': '设置', 'win.min': '最小化', 'win.close': '关闭', 'nav.back': '返回',
  'dev.title': '扬声器', 'dev.scanning': '正在扫描…', 'dev.rescan': '重新扫描',
  'dev.empty': '未发现设备', 'dev.emptyHint': '请确认电脑与 HomePod 连接同一 Wi-Fi。',
  'badge.ap1': 'AirPlay 1', 'badge.password': '需要密码', 'badge.homeOnly': '仅限家庭成员',
  'act.disconnect': '断开', 'act.start': '开始推流', 'act.stop': '停止推流', 'act.retry': '重新连接',
  'vol.title': '音量', 'vol.mute': '静音', 'vol.unmute': '取消静音',
  'cal.open': '自动校准', 'cal.details': '校准详情', 'cal.close': '收起', 'cal.cancel': '取消', 'cal.start': '开始校准', 'cal.reset': '恢复默认',
  'cal.mic': '麦克风', 'cal.default': '系统默认', 'cal.limit': '最低通过提前量 {0} ms', 'cal.estimated': '估算提前量下限 {0} ms',
  'cal.guard': '基础余量 {0} ms，动态追加 {1} ms',
  'cal.explain': '请把麦克风靠近 HomePod。校准时会暂停原音频，按当前音量播放约 30–60 秒的短音。录音仅在本机分析，不保存。麦克风不可用时自动静默估算。',
  'lat.title': '延迟', 'lat.Extreme': '极限', 'lat.Low': '低', 'lat.Balanced': '均衡', 'lat.Stable': '稳定', 'lat.VeryStable': '极稳',
  'lat.about': '约 {0} ms', 'lat.warnExtreme': '此档缓冲最少，网络波动时可能出现断音。',
  'lat.hintGood': '网络状况良好，可使用「低」档。', 'lat.apply': '切换',
  'src.title': '音源', 'src.SystemMix': '系统声音', 'src.SpecificDevice': '指定设备', 'src.SpecificProcess': '指定应用',
  'src.device': '播放设备', 'src.app': '应用', 'src.none': '暂无正在播放的应用', 'src.pick': '未选择', 'src.default': '默认',
  'diag.title': '诊断', 'diag.idle': '尚未开始推流', 'diag.sum': '已推流 {0} · 重传 {1} · 漂移 {2} ppm',
  'diag.packets': '已发包', 'diag.frames': '已发帧', 'diag.rtx': '重传请求', 'diag.rtxAns': '已应答',
  'diag.buf': '缓冲提前量', 'diag.target': '目标', 'diag.drift': '时钟漂移', 'diag.ratio': '重采样比', 'diag.rtt': 'RTSP 往返',
  'diag.key': '会话密钥', 'diag.keyOk': '已建立', 'diag.keyNo': '未建立', 'diag.address': '地址', 'diag.receiver': '接收端', 'diag.capture': '采集',
  'diag.padded': '补包', 'diag.dropped': '丢包', 'diag.discont': '采集断点', 'diag.timing': '上次对时', 'diag.secAgo': '{0} 秒前',
  'diag.reconnects': '重连次数', 'diag.sendErr': '发送失败', 'diag.chart': '缓冲提前量 · 近 60 秒',
  'diag.events': '最近事件', 'diag.noEvents': '暂无事件', 'diag.export': '导出诊断日志', 'diag.exported': '已导出',
  'diag.g.stream': '传输', 'diag.g.clock': '时钟', 'diag.g.link': '链路',
  'diag.rtxPair': '重传请求 / 已应答', 'diag.loss': '补包 / 丢包 / 采集断点',
  'set.title': '设置', 'set.general': '通用', 'set.startup': '开机启动', 'set.startupBlocked': '已被系统的「启动应用」设置禁用，请在任务管理器中恢复。',
  'set.startMin': '启动时最小化到托盘', 'set.close': '关闭窗口时', 'set.closeHide': '最小化到托盘', 'set.closeExit': '退出',
  'set.theme': '外观', 'set.themeSys': '跟随系统', 'set.themeLight': '浅色', 'set.themeDark': '深色',
  'set.lang': '语言', 'set.langZh': '中文', 'set.langEn': 'English', 'set.notify': '气泡通知',
  'set.hotkey': '全局快捷键', 'set.hotkeyRec': '请按下组合键…', 'set.hotkeyNone': '未设置',
  'set.conn': '连接', 'set.autoRe': '自动重连', 'set.attempts': '重试次数', 'set.autoLast': '启动时连接上次设备',
  'set.audio': '音频', 'set.dither': '抖动', 'set.ditherShaped': '噪声整形', 'set.ditherTpdf': 'TPDF', 'set.ditherOff': '关闭',
  'set.resample': '重采样质量', 'set.resStd': '标准', 'set.resHigh': '高',
  'set.adv': '高级', 'set.localName': '本机设备名', 'set.log': '日志级别', 'set.soft': '软件渲染',
  'set.about': '关于', 'set.version': '版本', 'set.aboutText': '协议实现依据 pyatv 源码核对，不含 Apple 专有代码。',
  'meter.title': '电平', 'meter.clip': '削波',
};

const EN = {
  'win.settings': 'Settings', 'win.min': 'Minimize', 'win.close': 'Close', 'nav.back': 'Back',
  'dev.title': 'Speakers', 'dev.scanning': 'Scanning…', 'dev.rescan': 'Rescan',
  'dev.empty': 'No Devices Found', 'dev.emptyHint': 'Make sure the PC and the HomePod are on the same Wi-Fi.',
  'badge.ap1': 'AirPlay 1', 'badge.password': 'Password Required', 'badge.homeOnly': 'Home Members Only',
  'act.disconnect': 'Disconnect', 'act.start': 'Start Streaming', 'act.stop': 'Stop Streaming', 'act.retry': 'Reconnect',
  'vol.title': 'Volume', 'vol.mute': 'Mute', 'vol.unmute': 'Unmute',
  'cal.open': 'Calibrate', 'cal.details': 'Details', 'cal.close': 'Close', 'cal.cancel': 'Cancel', 'cal.start': 'Start calibration', 'cal.reset': 'Reset',
  'cal.mic': 'Microphone', 'cal.default': 'System default', 'cal.limit': 'Lowest verified lead {0} ms', 'cal.estimated': 'Estimated lead limit {0} ms',
  'cal.guard': 'Base margin {0} ms, extra {1} ms',
  'cal.explain': 'Place the mic near the HomePod. Short sounds will replace the stream for 30–60 seconds at the current volume. Mic input stays in memory on this PC. Without a usable signal, latency is estimated silently.',
  'lat.title': 'Latency', 'lat.Extreme': 'Extreme', 'lat.Low': 'Low', 'lat.Balanced': 'Balanced', 'lat.Stable': 'Stable', 'lat.VeryStable': 'Max',
  'lat.about': '≈ {0} ms', 'lat.warnExtreme': 'This preset has the smallest margin. Audio may drop out on an unstable network.',
  'lat.hintGood': 'Your network looks good. “Low” should work well.', 'lat.apply': 'Switch',
  'src.title': 'Source', 'src.SystemMix': 'System Audio', 'src.SpecificDevice': 'Device', 'src.SpecificProcess': 'App',
  'src.device': 'Playback Device', 'src.app': 'App', 'src.none': 'No apps are playing audio', 'src.pick': 'Not Selected', 'src.default': 'Default',
  'diag.title': 'Diagnostics', 'diag.idle': 'Not streaming', 'diag.sum': 'Streamed {0} · {1} retransmits · {2} ppm drift',
  'diag.packets': 'Packets Sent', 'diag.frames': 'Frames Sent', 'diag.rtx': 'Retransmit Requests', 'diag.rtxAns': 'Answered',
  'diag.buf': 'Buffer Lead', 'diag.target': 'Target', 'diag.drift': 'Clock Drift', 'diag.ratio': 'Resample Ratio', 'diag.rtt': 'RTSP Round Trip',
  'diag.key': 'Session Key', 'diag.keyOk': 'Established', 'diag.keyNo': 'Not Established', 'diag.address': 'Address', 'diag.receiver': 'Receiver', 'diag.capture': 'Capture',
  'diag.padded': 'Padded', 'diag.dropped': 'Dropped', 'diag.discont': 'Capture Gaps', 'diag.timing': 'Last Clock Sync', 'diag.secAgo': '{0} s ago',
  'diag.reconnects': 'Reconnects', 'diag.sendErr': 'Send Errors', 'diag.chart': 'Buffer Lead · Last 60 s',
  'diag.events': 'Recent Events', 'diag.noEvents': 'No Events', 'diag.export': 'Export Diagnostics', 'diag.exported': 'Exported',
  'diag.g.stream': 'Stream', 'diag.g.clock': 'Clock', 'diag.g.link': 'Link',
  'diag.rtxPair': 'Retransmits / Answered', 'diag.loss': 'Padded / Dropped / Gaps',
  'set.title': 'Settings', 'set.general': 'General', 'set.startup': 'Launch at Startup', 'set.startupBlocked': 'Disabled in Windows Startup Apps. Re-enable it in Task Manager.',
  'set.startMin': 'Start Minimized to Tray', 'set.close': 'When Closing the Window', 'set.closeHide': 'Minimize to Tray', 'set.closeExit': 'Quit',
  'set.theme': 'Appearance', 'set.themeSys': 'System', 'set.themeLight': 'Light', 'set.themeDark': 'Dark',
  'set.lang': 'Language', 'set.langZh': '中文', 'set.langEn': 'English', 'set.notify': 'Balloon Notifications',
  'set.hotkey': 'Global Shortcut', 'set.hotkeyRec': 'Press a shortcut…', 'set.hotkeyNone': 'Not Set',
  'set.conn': 'Connection', 'set.autoRe': 'Auto Reconnect', 'set.attempts': 'Retry Attempts', 'set.autoLast': 'Connect to Last Device at Launch',
  'set.audio': 'Audio', 'set.dither': 'Dither', 'set.ditherShaped': 'Noise Shaped', 'set.ditherTpdf': 'TPDF', 'set.ditherOff': 'Off',
  'set.resample': 'Resampling Quality', 'set.resStd': 'Standard', 'set.resHigh': 'High',
  'set.adv': 'Advanced', 'set.localName': 'Device Name', 'set.log': 'Log Level', 'set.soft': 'Software Rendering',
  'set.about': 'About', 'set.version': 'Version', 'set.aboutText': 'Protocol implementation verified against the pyatv source. Contains no Apple proprietary code.',
  'meter.title': 'Level', 'meter.clip': 'Clipping',
};

export function t(key, ...args) {
  const table = S.app.lang === 'en-US' ? EN : ZH;
  let s = table[key] ?? ZH[key] ?? key;
  for (let i = 0; i < args.length; i++) s = s.replace('{' + i + '}', args[i]);
  return s;
}

// 时长：不足 1 小时 mm:ss，否则 h:mm:ss
export function clock(sec) {
  sec = Math.max(0, Math.floor(sec || 0));
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  const p = (n) => String(n).padStart(2, '0');
  return h ? `${h}:${p(m)}:${p(s)}` : `${p(m)}:${p(s)}`;
}
export const num = (n) => Number(n || 0).toLocaleString('en-US');
export const signed = (n, d = 1) => (n > 0 ? '+' : n < 0 ? '−' : '') + Math.abs(n).toFixed(d);
