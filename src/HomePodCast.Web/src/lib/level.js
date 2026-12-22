// 一只表：墙上的光、搁板边沿的电平表、触控面的灯都按同一帧、同一份平滑过的电平画。
// 没人订阅、或窗口收进托盘（页面不可见）时不排 rAF，零开销。
import { LV } from './store.svelte.js';

export const L = { l: 0, r: 0, lp: 0, rp: 0, mono: 0 };   // 平滑后的线性值：均方根（l / r）、峰值（lp / rp）、两声道均值
export const PERF = { soft: false };   // 页面没有显卡可用（设置里开了「软件渲染」）：每一帧都是处理器画的，省着来
const subs = new Set();
let raf = 0, last = 0;

const ease = (cur, to, dt, up, down) => cur + (to - cur) * (1 - Math.exp(-dt / (to > cur ? up : down)));

function frame(now) {
  raf = 0;
  if (now - last < (PERF.soft ? 30 : 12.5)) { kick(); return; }   // 高刷屏上封顶约 60–72 帧：都是柔光，再密看不出来，白占显卡；软件渲染时约 30 帧（电平本来就是每秒 30 次）
  const dt = Math.min(.05, Math.max(0, (now - last) / 1000));
  last = now;
  const fresh = now - LV.at < 300;   // 宿主停推（停流、窗口刚显示）后数据就不新鲜了：当成静音，表针自己落回去
  L.l = ease(L.l, fresh ? LV.lr : 0, dt, .035, .26);
  L.r = ease(L.r, fresh ? LV.rr : 0, dt, .035, .26);
  L.lp = ease(L.lp, fresh ? LV.lp : 0, dt, .012, .2);
  L.rp = ease(L.rp, fresh ? LV.rp : 0, dt, .012, .2);
  L.mono = (L.l + L.r) / 2;
  for (const f of subs) { try { f(dt, now / 1000); } catch (e) { console.error(e); } }
  kick();
}
function kick() {
  if (!raf && subs.size && !document.hidden && !held) raf = requestAnimationFrame(frame);
}
// 主页被设置页或诊断面板整个盖住时叫停：声场、电平表、顶灯都看不见，不必逐帧画；放开时从当前帧接着走。
let held = false;
export function hold(v) {
  if (held === !!v) return;
  held = !!v;
  if (!held) { last = performance.now(); kick(); }
}
export function onFrame(fn) {
  subs.add(fn);
  if (!raf) last = performance.now();
  kick();
  return () => subs.delete(fn);
}
document.addEventListener('visibilitychange', () => { if (!document.hidden) { last = performance.now(); kick(); } });

// 线性幅度 → 表盘位置（−60 dB…0 dB 线性铺开）
export const dbPos = (x) => (x <= .001 ? 0 : Math.min(1, Math.max(0, (20 * Math.log10(x) + 60) / 60)));
