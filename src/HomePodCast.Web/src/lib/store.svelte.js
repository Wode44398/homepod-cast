// 界面状态。前七段由宿主（HomePodCast.App 的 WebBridge）整段推过来，形状见 lib/host.js 顶部的约定；
// UI 是页面自己的状态（开着哪一页、哪张表单）。
export const S = $state({
  ready: false,
  app: { version: '', lang: 'zh-CN', dark: true, demo: false, machine: '' },
  session: { state: 'Idle', text: '', error: null, canToggle: false, device: null },
  devices: { scanning: false, selectedId: null, items: [] },
  source: { kind: 'SystemMix', options: [], detail: '', endpoints: [], endpointId: null, sessions: [], pid: 0, processSupported: true, processReason: null },
  volume: { value: 0, muted: false, db: 0 },
  latency: { frames: 0, fixedMs: 270, liveMs: 0, liveBufferMs: 0, goodNetworkHint: false, options: [], canCalibrate: false, calibrating: false, calibrated: false, calibrationStatus: '' },
  settings: {
    runAtStartup: false, startupBlocked: false, startMinimized: false, closeExits: false, themeIndex: 0, languageIndex: 0,
    notifications: true, hotkey: '', hotkeyError: null, autoReconnect: true, reconnectAttempts: 5, autoConnectLast: false,
    ditherIndex: 0, resampleIndex: 0, localName: '', logLevel: 'Info', logLevels: [], softwareRendering: false,
  },
  diag: null,
});

export const UI = $state({ page: 'main', diag: false, scrolled: false, hot: null, why: null });   // hot / why：搁板上指着的、正在说明原因的那台设备

// 电平：30 Hz 推过来，逐帧读，不走响应式（每秒几十次的赋值不该惊动任何组件）
export const LV = { lp: 0, lr: 0, rp: 0, rr: 0, at: 0 };

export const hasSession = () => S.session.state !== 'Idle' && S.session.state !== 'Failed';
export const streaming = () => S.session.state === 'Streaming';
