// 假后端：没有宿主时（直接用浏览器打开 dist/index.html）接上它，界面每一处都点得动。
// 行为照着真程序的状态机写：连接 → 配对 → 已连接 → 自动开始推流；切延迟档、掐线会重连；电平与诊断按推流状态给。
// 地址栏参数（截图、核对用）：?theme=dark|light  ?lang=zh-CN|en-US  ?state=idle|pairing|connected|streaming|reconnecting|failed|empty
//                              ?page=settings  ?diag=1  ?source=SpecificDevice|SpecificProcess  ?hint=1
//                              ?blocked=1（开机启动被系统禁用）  ?hkerr=1（快捷键被占用）
import { S, UI } from './store.svelte.js';
const TEXT = {
  'zh-CN': {
    Idle: '未连接', Pairing: '正在配对…', Connected: '已连接', Streaming: '推流中', Reconnecting: '正在重新连接（1/5）', Preempted: '已被其他设备接管', Failed: '连接已断开',
    homeOnly: '需在「家庭」App 中将此扬声器的访问权限设为「同一网络中的任何人」。',
    failed: '无法连接扬声器，请确认电脑与设备连接同一 Wi-Fi 后重试。',
    conflict: '此组合键已被其他程序占用。',
    fmt: (f) => `${f.rate} Hz · ${f.depth} · ${f.ch} 声道 → 44100 Hz / 16-bit`,
    ev: ['会话已建立', '开始推流', '时间同步已完成', '采集链路已就绪'],
  },
  'en-US': {
    Idle: 'Not connected', Pairing: 'Pairing…', Connected: 'Connected', Streaming: 'Streaming', Reconnecting: 'Reconnecting (1/5)', Preempted: 'Taken over by another device', Failed: 'Disconnected',
    homeOnly: 'In the Home app, set speaker access to “Anyone on the Same Network”.',
    failed: 'Unable to connect. Make sure the PC and the speaker are on the same Wi-Fi, then try again.',
    conflict: 'This shortcut is in use by another app.',
    fmt: (f) => `${f.rate} Hz · ${f.depth} · ${f.ch} ch → 44100 Hz / 16-bit`,
    ev: ['Session established', 'Streaming started', 'Clock sync completed', 'Capture ready'],
  },
};
const PRESETS = [
  { key: 'Extreme', frames: -5513, ms: 145, bufferMs: -125, experimental: true },
  { key: 'Low', frames: -3308, ms: 195, bufferMs: -75, experimental: false },
  { key: 'Balanced', frames: 0, ms: 270, bufferMs: 0, experimental: false },
  { key: 'Stable', frames: 11025, ms: 520, bufferMs: 250, experimental: false },
  { key: 'VeryStable', frames: 33075, ms: 1020, bufferMs: 750, experimental: false },
];

export function createMock(emit) {
  const q = new URLSearchParams(location.search);
  const sysDark = () => matchMedia('(prefers-color-scheme: dark)').matches;
  const themeQ = q.get('theme');
  const T = () => TEXT[st.app.lang] || TEXT['zh-CN'];
  const zh = () => st.app.lang === 'zh-CN';

  const devs = () => [
    { id: 'a', name: zh() ? '客厅' : 'Living Room', model: zh() ? 'HomePod（第 2 代）' : 'HomePod (2nd generation)', address: '192.168.1.23', kind: 'Round', ap2: true, password: false, homeOnly: false, selectable: true, hint: null },
    { id: 'b', name: zh() ? '卧室' : 'Bedroom', model: 'HomePod mini', address: '192.168.1.31', kind: 'Round', ap2: true, password: false, homeOnly: false, selectable: true, hint: null },
    { id: 'c', name: zh() ? '书房' : 'Study', model: 'Apple TV 4K', address: '192.168.1.40', kind: 'Box', ap2: true, password: false, homeOnly: false, selectable: true, hint: null },
    { id: 'd', name: zh() ? '厨房' : 'Kitchen', model: 'HomePod mini', address: '192.168.1.36', kind: 'Round', ap2: true, password: false, homeOnly: true, selectable: false, hint: T().homeOnly },
  ];

  const st = {
    app: { version: '1.0.0', lang: q.get('lang') || 'zh-CN', dark: themeQ ? themeQ === 'dark' : sysDark(), demo: true, machine: 'MY-PC' },
    session: { state: 'Idle', text: '', error: null, canToggle: false, device: null },
    devices: { scanning: false, selectedId: null, items: [] },
    source: {
      kind: q.get('source') || 'SystemMix',
      options: [{ kind: 'SystemMix', enabled: true }, { kind: 'SpecificDevice', enabled: true }, { kind: 'SpecificProcess', enabled: true }, { kind: 'LocalFile', enabled: true }],
      detail: '',
      endpoints: [
        { id: 'e1', name: 'LG UltraFine (NVIDIA High Definition Audio)', isDefault: true, isCapture: false },
        { id: 'e2', name: '扬声器 (Realtek(R) Audio)', isDefault: false, isCapture: false },
        { id: 'e3', name: 'HDB 630 (Bluetooth)', isDefault: false, isCapture: false },
        { id: 'e4', name: '麦克风 (Realtek(R) Audio)', isDefault: false, isCapture: true },
      ],
      endpointId: 'e1',
      sessions: [
        { pid: 4120, name: 'msedge', title: 'YouTube', icon: null },
        { pid: 9876, name: 'Spotify', title: 'Spotify Premium', icon: null },
        { pid: 2222, name: 'PotPlayerMini64', title: '', icon: null },
      ],
      pid: 4120, processSupported: true, processReason: null,
    },
    volume: { value: 34, muted: false, db: -19.8 },
    latency: { frames: -3308, fixedMs: 270, liveMs: 0, liveBufferMs: 0, goodNetworkHint: q.get('hint') === '1', options: PRESETS, canCalibrate: false, calibrating: false, calibrated: false, calibrationStatus: '' },
    settings: {
      runAtStartup: true, startupBlocked: q.get('blocked') === '1', startMinimized: false, closeExits: false, themeIndex: themeQ ? (themeQ === 'dark' ? 2 : 1) : 0, languageIndex: q.get('lang') ? (q.get('lang') === 'zh-CN' ? 1 : 2) : 0,
      notifications: true, hotkey: 'Ctrl+Shift+H', hotkeyError: q.get('hkerr') === '1' ? TEXT[q.get('lang') === 'en-US' ? 'en-US' : 'zh-CN'].conflict : null, autoReconnect: true, reconnectAttempts: 5, autoConnectLast: true,
      ditherIndex: 0, resampleIndex: 0, localName: 'MY-PC', logLevel: 'Info', logLevels: ['Error', 'Warn', 'Info', 'Debug', 'Trace'], softwareRendering: false,
    },
  };

  let timers = [], startedAt = 0, packets = 0, exported = null, history = [];
  globalThis.__hpc = { S, UI, mock: st };   // 核对用：控制台 / 自动化里读页面状态和假后端收到的值（只在没有宿主时存在）
  const later = (ms, fn) => { const id = setTimeout(fn, ms); timers.push(id); return id; };
  const clearAll = () => { timers.forEach(clearTimeout); timers = []; };
  const preset = () => PRESETS.find((p) => p.frames === st.latency.frames) || PRESETS[2];
  const fmt = () => T().fmt({ rate: 48000, depth: '32-bit float', ch: 2 });

  function push() { st.latency.canCalibrate = st.session.state === 'Streaming' && !st.latency.calibrating; emit({ t: 'state', s: JSON.parse(JSON.stringify(st)) }); }
  function setState(s, extra = {}) {
    const dev = extra.device !== undefined ? extra.device : st.session.device;
    st.session = { state: s, text: T()[s], error: extra.error || null, canToggle: s === 'Connected' || s === 'Streaming', device: s === 'Idle' || s === 'Failed' ? null : dev };
    if (s === 'Streaming') { if (!startedAt) { startedAt = Date.now(); packets = 0; history = []; } }
    else { startedAt = 0; st.latency.liveMs = 0; st.latency.liveBufferMs = 0; emit({ t: 'lv', v: [0, 0, 0, 0] }); }
    push();
  }
  function connect(id, fast) {
    const d = devs().find((x) => x.id === id && x.selectable);
    if (!d) return;
    clearAll();
    st.devices.selectedId = id;
    setState('Pairing', { device: { id: d.id, name: d.name, model: d.model, address: d.address, kind: d.kind } });
    later(fast ? 0 : 1100, () => { setState('Connected'); later(fast ? 0 : 500, () => setState('Streaming')); });
  }
  function scan(ms = 2200) {
    st.devices.scanning = true; push();
    const all = devs();
    if (q.get('state') === 'empty') { later(ms, () => { st.devices.scanning = false; push(); }); return; }
    all.forEach((d, i) => later(250 + i * 330, () => { if (!st.devices.items.some((x) => x.id === d.id)) st.devices.items = [...st.devices.items, d]; push(); }));
    later(ms, () => { st.devices.scanning = false; push(); });
  }
  function relang() {
    st.devices.items = devs().filter((d) => st.devices.items.some((x) => x.id === d.id));
    if (st.session.device) { const d = devs().find((x) => x.id === st.session.device.id); if (d) st.session.device = { id: d.id, name: d.name, model: d.model, address: d.address, kind: d.kind }; }
    st.session.text = T()[st.session.state];
    st.source.detail = fmt();
  }
  const dbOf = (v) => (v <= 0 ? -144 : -30 * (1 - v / 100));

  // 电平：有节拍的假音乐（两声道略有不同）
  let lvTimer = 0, ph = 0;
  function levelTick() {
    if (st.session.state !== 'Streaming') return;
    ph += 1 / 30;
    const beat = Math.exp(-((ph * 2) % 1) * 5.5);
    const slow = .5 + .5 * Math.sin(ph * .7), mid = .5 + .5 * Math.sin(ph * 3.1 + 1);
    const base = .1 + .16 * slow + .1 * mid + .3 * beat;
    const l = Math.max(0, base * (1 + .14 * Math.sin(ph * 5.3)) + (Math.random() - .5) * .04);
    const r = Math.max(0, base * (1 + .14 * Math.cos(ph * 4.1)) + (Math.random() - .5) * .04);
    emit({ t: 'lv', v: [Math.min(1.05, l * 1.55), l, Math.min(1.05, r * 1.55), r] });
  }
  function diagTick() {
    const on = st.session.state === 'Streaming';
    const p = preset();
    let buf = 0;
    if (on) {
      packets += 125;
      buf = p.bufferMs + (Math.random() - .5) * 6 + Math.sin(Date.now() / 4000) * 3;
      history.push(Math.round(buf)); if (history.length > 60) history.shift();
      const live = Math.round(buf + 270);
      if (live !== st.latency.liveMs) { st.latency.liveMs = live; st.latency.liveBufferMs = buf; push(); }
    }
    emit({ t: 'diag', d: {
      streaming: on, elapsed: on ? Math.floor((Date.now() - startedAt) / 1000) + (q.get('state') === 'streaming' ? 2533 : 0) : 0,
      packets, frames: packets * 352, rtxReq: 0, rtxAns: 0,
      queueTarget: p.bufferMs, queueActual: Math.round(buf), bufTarget: p.bufferMs, bufActual: buf, latency: on ? Math.round(buf + 270) : 0,
      drift: on ? 1.2 + Math.sin(Date.now() / 9000) * .3 : 0, ratio: on ? 0.918751 : 1, rtt: on ? 3 : 0,
      key: st.session.state !== 'Idle' && st.session.state !== 'Failed', agent: st.session.device ? 'AirTunes/960.13.1' : null, model: st.session.device ? 'AudioAccessory6,1' : null,
      backend: on ? (zh() ? '端点 loopback' : 'Endpoint loopback') : null, padded: 0, dropped: 0, discont: 0, rebuilds: 0, sendErrors: 0,
      timingAgeMs: on ? 1400 + Math.random() * 1500 : -1, reconnects: 0,
      history: history.slice(), events: on || st.session.device ? T().ev.map((e, i) => `14:${String(52 - i).padStart(2, '0')}:07  ${e}`) : [], exportedPath: exported,
    } });
  }

  function handle(m) {
    switch (m.c) {
      case 'ready': {
        st.source.detail = fmt();
        const s0 = q.get('state');
        if (s0 && s0 !== 'idle' && s0 !== 'empty') st.devices.items = devs();
        push();
        if (!lvTimer) { lvTimer = setInterval(levelTick, 33); setInterval(diagTick, 1000); }
        if (s0 === 'streaming' || s0 === 'connected' || s0 === 'pairing' || s0 === 'reconnecting') {
          const d = devs()[0], dev = { id: d.id, name: d.name, model: d.model, address: d.address, kind: d.kind };
          setState(s0 === 'streaming' ? 'Streaming' : s0 === 'connected' ? 'Connected' : s0 === 'pairing' ? 'Pairing' : 'Reconnecting', { device: dev });
          // 直接从「推流中」开场时（截图用）：补上此前一分钟的采样和发包数，和 42 分钟的时长对得上
          if (s0 === 'streaming') { const b = preset().bufferMs; history = Array.from({ length: 59 }, (_, i) => Math.round(b + Math.sin(i / 6.5) * 3 + Math.sin(i * 1.9) * 2.2 + (i === 37 ? -9 : 0))); packets = 2533 * 125; }
          diagTick();
        } else if (s0 === 'failed') setState('Failed', { error: T().failed });
        else if (!s0 || s0 === 'empty') scan();
        if (q.get('page') === 'settings') emit({ t: 'nav', to: 'settings' });
        if (q.get('diag') === '1') UI.diag = true;   // 诊断面板是页面自己的状态，宿主管不着：假后端直接替人点开
        break;
      }
      case 'connect': connect(m.id); break;
      case 'disconnect': clearAll(); setState('Idle'); break;
      case 'toggleStream':
        if (st.session.state === 'Streaming') setState('Connected');
        else if (st.session.state === 'Connected') setState('Streaming');
        break;
      case 'retry': if (st.devices.selectedId) connect(st.devices.selectedId); else setState('Idle'); break;
      case 'rescan': scan(); break;
      case 'setVolume': st.volume.value = Math.max(0, Math.min(100, Math.round(m.v))); st.volume.db = dbOf(st.volume.value); push(); break;
      case 'nudgeVolume': st.volume.value = Math.max(0, Math.min(100, st.volume.value + m.d)); st.volume.db = dbOf(st.volume.value); push(); break;
      case 'toggleMute': st.volume.muted = !st.volume.muted; push(); break;
      case 'setSource': st.source.kind = m.kind; push(); break;
      case 'setEndpoint': st.source.endpointId = m.id; push(); break;
      case 'setProcess': st.source.pid = m.pid; push(); break;
      case 'setLatency': {
        if (st.latency.frames === m.frames) break;
        st.latency.frames = m.frames;
        if (st.session.state === 'Streaming') { const dev = st.session.device; setState('Reconnecting', { device: dev }); later(900, () => setState('Streaming')); }
        else push();
        break;
      }
      case 'calibrate':
        Object.assign(st.latency, { calibrating: true, calibrationStatus: zh() ? '正在测试提前量 · -144 ms' : 'Testing lead · -144 ms' }); push();
        later(2600, () => { Object.assign(st.latency, { calibrating: false, calibrated: true, acoustic: true, floor: -144, guard: 32, liveGuard: 0, calibrationStatus: zh() ? '聚合校准 · 余量 32 ms' : 'Calibrated · margin 32 ms' }); push(); });
        break;
      case 'cancelCalibration': clearAll(); Object.assign(st.latency, { calibrating: false, calibrationStatus: '' }); push(); break;
      case 'resetCalibration': Object.assign(st.latency, { calibrated: false, calibrationStatus: '' }); push(); break;
      case 'applyLowLatency': st.latency.goodNetworkHint = false; handle({ c: 'setLatency', frames: -3308 }); push(); break;
      case 'set': {
        st.settings[m.k] = m.v;
        if (m.k === 'themeIndex') st.app.dark = m.v === 0 ? sysDark() : m.v === 2;
        if (m.k === 'languageIndex') { st.app.lang = m.v === 2 ? 'en-US' : 'zh-CN'; relang(); }
        if (m.k === 'hotkey') st.settings.hotkeyError = /Ctrl\+Alt\+Delete/i.test(m.v) ? T().conflict : null;
        if (m.k === 'localName' && !String(m.v).trim()) st.settings.localName = st.app.machine;
        push();
        break;
      }
      case 'exportDiag': setTimeout(() => { exported = 'C:\\Users\\you\\Desktop\\HomePodCast-diag-20261219-1452.zip'; diagTick(); }, 700); break;
      case 'nav': break;
      case 'win': break;
    }
  }
  return { handle };
}
