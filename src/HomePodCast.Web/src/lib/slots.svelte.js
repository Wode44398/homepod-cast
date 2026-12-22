// 没连接时搁板上的排位：n 台设备各占一列，列宽够就摊开、不够就横着滚（滚轮 / 焦点走到哪滚到哪）。
import { S, UI } from './store.svelte.js';
import { send } from './host.js';
import { G } from './stage.svelte.js';
import { modelOf } from './devices.js';

const WIDE = { homepod: 142, mini: 98, box: 93, speaker: 106 }, TALL = { homepod: 165, mini: 82, box: 42, speaker: 178 };
export const Scroll = $state({ x: 0 });

export function slots() {
  const it = S.devices.items, n = Math.max(1, it.length), pad = 14;
  const col = Math.max(84, Math.min(196, (G.w - pad * 2) / n));
  // 全体同一个比例：取列宽和舞台高度都放得下的最大值，相对大小保持真实
  const w = Math.max(...it.map((d) => WIDE[modelOf(d)]), 98), h = Math.max(...it.map((d) => TALL[modelOf(d)]), 82);
  const mm = Math.min((col - 14) / w, (G.foot - 128) / h, .98);
  const total = col * n, over = Math.max(0, total - (G.w - pad * 2)), sx = Math.min(over, Scroll.x);
  const x0 = over ? pad - sx : (G.w - total) / 2;
  return { n, col, mm, over, x0, x: (i) => x0 + col * (i + .5) };
}
export function reveal(i) {
  const s = slots();
  if (!s.over) return;
  const l = s.col * i - Scroll.x;
  if (l < 0) Scroll.x += l; else if (l + s.col > G.w - 28) Scroll.x += l + s.col - (G.w - 28);
}
// 点一台：能连就连；连不上的把原因亮出来（锚在它自己名字下面）
export function connect(d) {
  if (d.selectable) { UI.why = null; send('connect', { id: d.id }); }
  else UI.why = UI.why === d.id ? null : d.id;
}
