// 量字宽：分段控件各段等宽，整条宽度得按最长那一段的字来定（中文 / 英文差得多），量出来交给排版决定放行尾还是另起一行。
const SANS = '"Segoe UI Variable Text", "Segoe UI", "Noto Sans SC", "Microsoft YaHei UI", "PingFang SC", system-ui, sans-serif';
let ctx = null;

export function textWidth(text, font) {
  ctx ??= document.createElement('canvas').getContext('2d');
  ctx.font = font;
  return ctx.measureText(String(text ?? '')).width;
}

// bridge 的分段（ios27/Segmented）：字 13.33 Semibold（选中态），段内左右各 6、段间 4、外圈内距 2
export function segWidth(options, { min = 48, breath = 24 } = {}) {
  let m = 0;
  for (const o of options) m = Math.max(m, textWidth(o.label, `600 13.33px ${SANS}`));
  const cell = Math.max(min, Math.ceil(m) + breath);
  return options.length * cell + (options.length - 1) * 4 + 4;
}
