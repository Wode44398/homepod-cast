// 页面 ↔ 宿主（HomePodCast.App 里的 WebBridge，经 WebView2 的 postMessage）。没有宿主时接假后端（lib/mock.js）。
//
// 宿主 → 页面（JSON 对象）：
//   { t: 'state', s: { app, session, devices, source, volume, latency, settings } }   整份快照，有变化就推（宿主那边合并过）
//   { t: 'diag',  d: { … } }                                                          诊断，1 Hz，窗口显示着才推
//   { t: 'lv',    v: [左峰值, 左均方根, 右峰值, 右均方根] }                              电平，线性 0..1+，约 30 Hz，推流且窗口显示着才推
//   { t: 'nav',   to: 'settings' | 'main' }                                           宿主要求换页（托盘菜单的「设置…」）
//
// 页面 → 宿主：{ c: 命令, …参数 }
//   ready · connect{id} · disconnect · toggleStream · retry · rescan
//   setVolume{v 0..100} · nudgeVolume{d} · toggleMute
//   setSource{kind} · setEndpoint{id} · setProcess{pid}
//   setLatency{frames} · applyLowLatency · calibrate{mic} · cancelCalibration · resetCalibration
//   set{k, v}（设置项，键名同 state.settings）· exportDiag · nav{to} · win{a: 'minimize' | 'close'}
import { S, UI, LV } from './store.svelte.js';
import { createMock } from './mock.js';

const wv = globalThis.chrome?.webview;
export const hosted = !!wv;
let mock = null;

export function send(c, extra) {
  const m = extra ? { c, ...extra } : { c };
  if (wv) wv.postMessage(m); else mock?.handle(m);
}

function receive(m) {
  if (!m || typeof m !== 'object') return;
  switch (m.t) {
    case 'state':
      for (const k in m.s) if (k in S) S[k] = m.s[k];
      S.ready = true;
      break;
    case 'diag': S.diag = m.d; break;
    case 'lv': LV.lp = m.v[0]; LV.lr = m.v[1]; LV.rp = m.v[2]; LV.rr = m.v[3]; LV.at = performance.now(); break;
    case 'nav': UI.page = m.to === 'settings' ? 'settings' : 'main'; if (UI.page === 'settings') UI.diag = false; break;
  }
}

export function start() {
  if (wv) wv.addEventListener('message', (e) => receive(e.data));
  else mock = createMock(receive);
  send('ready');
}

// 换页：页面自己先换（动画立刻起），再告诉宿主（托盘、Esc 两边对得上）
export function go(page) {
  UI.page = page;
  if (page === 'settings') UI.diag = false;
  send('nav', { to: page });
}
