// 高度顺着走的进出场：一行提示、一条结果冒出来时，把下面的内容平着推开，不跳。
// 进场：高度从 0 长到自然高（上下内距、外距一起带上），文字晚一拍显出来；退场用 shrink——同一套，更短、加速收走。
import { cubicOut, cubicIn } from 'svelte/easing';

const calm = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

export function grow(node, { duration = 320, delay = 0, easing = cubicOut } = {}) {
  if (calm()) return { duration: 0 };
  const cs = getComputedStyle(node);
  const h = parseFloat(cs.height) || 0, pt = parseFloat(cs.paddingTop) || 0, pb = parseFloat(cs.paddingBottom) || 0;
  const mt = parseFloat(cs.marginTop) || 0, mb = parseFloat(cs.marginBottom) || 0;
  return {
    delay, duration, easing,
    css: (t) => `overflow:hidden;min-height:0;height:${(t * h).toFixed(2)}px;padding-top:${(t * pt).toFixed(2)}px;padding-bottom:${(t * pb).toFixed(2)}px;`
      + `margin-top:${(t * mt).toFixed(2)}px;margin-bottom:${(t * mb).toFixed(2)}px;opacity:${Math.max(0, Math.min(1, (t - .4) / .5)).toFixed(3)};`,
  };
}

export const shrink = (node, p = {}) => grow(node, { duration: 170, easing: cubicIn, ...p });
