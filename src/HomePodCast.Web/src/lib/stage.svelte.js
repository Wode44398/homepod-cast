// 舞台的尺寸：窗口多大，搁板就摆在哪。画墙的画布、设备、搁板边沿的电平表都从这里取数，保证严丝合缝。
import { FRAME, CLOSEUP, shape } from './devices.js';

export const DEPTH = 27;  // 设备落地点到搁板前沿
export const G = $state({ w: 420, h: 720, edge: 338, foot: 311, back: 285 });

// 控制台要多高给多高（多出一行选择、一句提示时舞台自己让出来），剩下的归舞台；窗口太矮时舞台保底，整页可滚
export function resize(w, h, front) {
  const edge = Math.round(Math.max(204, Math.min(500, h - front)));
  G.w = w; G.h = h; G.edge = edge; G.foot = edge - DEPTH; G.back = edge - DEPTH - 26;
}
// 上台那台设备：每毫米多少像素。机身顶到顶栏底下留一口气，也不能宽过窗口
export function heroScale(model) {
  const b = shape(model).box, top = (shape(model).foot[1] - b[1]) * FRAME[1], wide = (b[2] - b[0]) * FRAME[0];
  const base = (G.foot - 74) / ((shape('homepod').foot[1] - shape('homepod').box[1]) * FRAME[1]);
  return Math.min(base * CLOSEUP[model], (G.foot - 74) / top, (G.w * .62) / wide);
}
// 逐帧共享、不走响应式：找设备时扫过墙面的那束光此刻在哪（x，强度）
export const BEAM = { x: -999, a: 0 };
