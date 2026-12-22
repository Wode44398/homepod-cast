<script>
  // 缓冲提前量近 60 秒的走势：一条墨线、一条目标虚线、左侧两三个刻度数字，没有填充和彩色。
  // 每秒来一个新采样。整条线按每秒一格的匀速往左走（新点从右缘外流进来，右端那颗点就是「此刻」），不是一秒一跳；
  // 纵轴范围变了也是缓着过去。没有东西在动时不排帧。
  import { onMount, untrack } from 'svelte';

  let { history = [], target = 0, live = false, dark = false, empty = '' } = $props();

  const PAD = { l: 40, r: 10, t: 11, b: 11 }, SLOTS = 59;
  const STEPS = [2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000, 2000, 5000];
  const calm = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

  let wrap = $state(), cv = $state();
  let g = null, W = 0, H = 0, dpr = 1;
  let data = [], tgt = 0, ticks = [];
  let lo = 0, hi = 1, wLo = 0, wHi = 1, scaled = false;   // 纵轴：当前范围朝想要的范围缓动
  let offset = 0;                                         // 画面比数据落后几个采样：新点进来 +1，再匀速追平
  let fade = 1, wFade = 1;                                // 停流后留着最后那段线，淡下去
  let raf = 0, last = 0, ink = '29, 27, 24', mono = 'monospace', stale = true;

  // 想要的纵轴：数据与目标的范围上下各留四分之一；刻度取落在范围里的整数倍，至多三个
  function scale(arr, t) {
    let a = t, b = t;
    for (const v of arr) { if (v < a) a = v; if (v > b) b = v; }
    const span = Math.max(b - a, 10), l = a - span * .25, h = b + span * .25;
    for (const s of STEPS) {
      const list = [];
      for (let v = Math.ceil(l / s) * s; v <= h + 1e-9; v += s) list.push(v);
      if (list.length <= 3) return [l, h, list];
    }
    return [l, h, []];
  }
  // 新的一份比上一份往前走了几个采样：一样 → 0；接不上（换了一段）→ −1
  function advance(a, b) {
    if (!a.length || !b.length) return -1;
    for (let k = 0; k <= Math.min(4, a.length); k++) {
      const m = a.length - k, add = b.length - m;
      if (add < 0 || add > 4) continue;
      let ok = true;
      for (let i = 0; i < m; i++) if (a[k + i] !== b[i]) { ok = false; break; }
      if (ok) return add;
    }
    return -1;
  }
  function accept(next, t, isLive) {
    const add = advance(data, next);
    data = next.slice(); tgt = t;
    [wLo, wHi, ticks] = scale(data, t);
    if (!scaled) { lo = wLo; hi = wHi; scaled = true; }
    if (add > 0 && isLive && !calm()) offset = Math.min(offset + add, 3);
    else if (add < 0) { offset = 0; lo = wLo; hi = wHi; }
    wFade = isLive ? 1 : .42;
    if (calm()) { lo = wLo; hi = wHi; fade = wFade; }
    wakeUp();
  }

  const px = (v) => (Math.round(v * dpr) + .5) / dpr;   // 发丝线落在物理像素正中
  const neat = (v) => (v < 0 ? '−' : '') + Math.abs(Math.round(v));
  function draw() {
    if (!g || W < 80) return;
    if (stale) { const cs = getComputedStyle(cv); ink = cs.getPropertyValue('--ink-rgb').trim() || ink; mono = cs.getPropertyValue('--mono').trim() || mono; stale = false; }
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
    g.clearRect(0, 0, W, H);
    const x0 = PAD.l, x1 = W - PAD.r, y0 = PAD.t, y1 = H - PAD.b, n = data.length;
    const A = (a) => `rgba(${ink}, ${a})`;
    const hair = 1 / dpr;
    if (!n) {
      g.strokeStyle = A(.1); g.lineWidth = hair;
      g.beginPath(); g.moveTo(x0, px((y0 + y1) / 2)); g.lineTo(x1, px((y0 + y1) / 2)); g.stroke();
      return;
    }
    const Y = (v) => y1 - (v - lo) / Math.max(1e-6, hi - lo) * (y1 - y0);
    // 刻度：发丝线 + 左侧数字
    g.font = `400 10.5px ${mono}`; g.textAlign = 'right'; g.textBaseline = 'middle';
    for (const v of ticks) {
      const y = Y(v);
      if (y < y0 - 2 || y > y1 + 2) continue;
      g.strokeStyle = A(.085); g.lineWidth = hair;
      g.beginPath(); g.moveTo(x0, px(y)); g.lineTo(x1, px(y)); g.stroke();
      g.fillStyle = A(.46);
      g.fillText(neat(v), x0 - 9, y + .5);
    }
    // 目标：虚线
    const yt = px(Y(tgt));
    g.strokeStyle = A(.46); g.lineWidth = 1; g.setLineDash([3, 3.5]);
    g.beginPath(); g.moveTo(x0, yt); g.lineTo(x1, yt); g.stroke();
    g.setLineDash([]);
    // 走势：采样 i（0 最旧）在「距今几格」= n − 1 − i，再加上还没追平的 offset
    const step = (x1 - x0) / SLOTS;
    g.save();
    g.globalAlpha = fade;
    g.beginPath(); g.rect(x0, 0, x1 - x0, H); g.clip();
    g.strokeStyle = A(1); g.lineWidth = 1.7; g.lineJoin = 'round'; g.lineCap = 'round';
    g.beginPath();
    for (let i = 0; i < n; i++) {
      const x = x1 - (n - 1 - i - offset) * step, y = Y(data[i]);
      if (i) g.lineTo(x, y); else g.moveTo(x, y);
    }
    g.stroke();
    g.restore();
    // 此刻：右端那颗点（值在最近两个采样之间按进度插出来）
    if (wFade === 1) {
      const fl = Math.min(n - 1, Math.floor(offset)), ce = Math.min(n - 1, fl + 1);
      const v = data[n - 1 - fl] + (data[n - 1 - ce] - data[n - 1 - fl]) * (offset - Math.floor(offset));
      g.globalAlpha = fade;
      g.fillStyle = A(1);
      g.beginPath(); g.arc(x1, Y(v), 2.9, 0, Math.PI * 2); g.fill();
      g.globalAlpha = 1;
    }
  }

  function frame(now) {
    raf = 0;
    const dt = Math.min(.1, Math.max(0, (now - last) / 1000));
    last = now;
    let moving = false;
    if (offset > 0) { offset = Math.max(0, offset - dt * Math.max(1, offset)); moving ||= offset > 0; }
    const k = 1 - Math.exp(-dt / .2);
    if (Math.abs(wLo - lo) > .02 || Math.abs(wHi - hi) > .02) { lo += (wLo - lo) * k; hi += (wHi - hi) * k; moving = true; } else { lo = wLo; hi = wHi; }
    if (Math.abs(wFade - fade) > .01) { fade += (wFade - fade) * (1 - Math.exp(-dt / .14)); moving = true; } else fade = wFade;
    draw();
    if (moving) kick();
  }
  function kick() { if (!raf && !document.hidden) raf = requestAnimationFrame(frame); }
  function wakeUp() { if (!raf) last = performance.now(); kick(); }

  onMount(() => {
    g = cv.getContext('2d');
    const size = () => {
      W = wrap.clientWidth; H = wrap.clientHeight; dpr = Math.max(1, Math.min(3, window.devicePixelRatio || 1));
      cv.width = Math.round(W * dpr); cv.height = Math.round(H * dpr);
      draw();
    };
    const ro = new ResizeObserver(size);
    ro.observe(wrap);
    size();
    const vis = () => { if (!document.hidden) { offset = 0; wakeUp(); } };
    document.addEventListener('visibilitychange', vis);
    return () => { ro.disconnect(); document.removeEventListener('visibilitychange', vis); cancelAnimationFrame(raf); };
  });
  $effect(() => { const next = history ?? [], t = +target || 0, on = !!live; untrack(() => accept(next, t, on)); });
  $effect(() => { dark; untrack(() => { stale = true; wakeUp(); }); });
</script>

<div class="lc" bind:this={wrap}>
  <canvas bind:this={cv} aria-hidden="true"></canvas>
  {#if !history?.length && empty}<span class="none">{empty}</span>{/if}
</div>

<style>
  .lc { position: relative; height: 112px; }
  canvas { position: absolute; inset: 0; width: 100%; height: 100%; display: block; }
  .none { position: absolute; inset: 0; display: grid; place-items: center; padding-bottom: 22px; font-size: 13px; line-height: 18px; color: var(--i-label2); pointer-events: none; }
</style>
