<script>
  // 触控面里的灯（真机顶上那块光）。推流时三团光在玻璃底下慢慢打转，左右声道各带自己的颜色，响一下亮一下；
  // 配对时一段白光绕圈；已连接、没在推流时只留一层微白。画在一张小画布上，按触控面的透视压扁。
  import { S } from '../lib/store.svelte.js';
  import { L, onFrame } from '../lib/level.js';
  let { rx, ry } = $props();     // 触控面椭圆的半径，CSS 像素（未缩放）
  let cv = $state(), halo = $state();
  const mode = $derived.by(() => { const s = S.session.state; return s === 'Streaming' ? 'live' : s === 'Pairing' || s === 'Reconnecting' ? 'pair' : 'on'; });
  let ph = 0, a = 0, lv = 0, sp = 0;

  $effect(() => {
    if (!cv) return;
    const m = mode, dark = S.app.dark, k = 2, g = cv.getContext('2d');
    cv.width = Math.round(rx * 2 * k); cv.height = Math.round(ry * 2 * k);
    const cs = getComputedStyle(cv), A = `rgb(${cs.getPropertyValue('--lch')})`, B = `rgb(${cs.getPropertyValue('--rch')})`, W = dark ? '#fff' : '#fffdf8';
    const blob = (x, y, r, c, al) => {
      const gr = g.createRadialGradient(x, y, 0, x, y, r), t = c.startsWith('rgb') ? c.replace('rgb(', 'rgba(').replace(')', ', ') : 'rgba(255, 255, 255, ';
      gr.addColorStop(0, t + al + ')'); gr.addColorStop(.45, t + al * .5 + ')'); gr.addColorStop(1, t + '0)');
      g.fillStyle = gr; g.beginPath(); g.arc(x, y, r, 0, 7); g.fill();
    };
    let still = 0;
    const off = onFrame((dt) => {
      const ease = (c, t, r) => c + (t - c) * (1 - Math.exp(-dt / r));
      lv = ease(lv, m === 'live' ? Math.min(1, Math.pow(L.mono, .7) * 1.7) : 0, .05);
      a = ease(a, m === 'live' ? 1 : 0, .3); sp = ease(sp, m === 'pair' ? 1 : 0, .25);
      ph += dt * (.5 + lv * .9);
      g.setTransform(1, 0, 0, 1, 0, 0); g.clearRect(0, 0, cv.width, cv.height);
      g.setTransform(rx * k, 0, 0, ry * k, cv.width / 2, cv.height / 2);   // 往下都在单位圆里画
      g.save(); g.beginPath(); g.arc(0, 0, 1, 0, 7); g.clip();
      g.globalCompositeOperation = dark ? 'lighter' : 'source-over';
      const base = .10 + .10 * (1 - a);
      blob(0, 0, 1.1, W, dark ? base : base * 2);
      if (a > .01) {
        const r = .66 + lv * .42, d = .5 + .06 * Math.sin(ph * 1.7), al = a * (.34 + .6 * lv);
        blob(Math.cos(ph) * d - .1, Math.sin(ph) * d, r, A, al);
        blob(Math.cos(ph + 3.0) * d + .1, Math.sin(ph + 3.0) * d, r, B, al);
        blob(Math.cos(-ph * .7) * .25, Math.sin(-ph * .7) * .25, .26 + lv * .36, W, al * (dark ? .5 : .9));
      }
      if (sp > .01) {
        const t = performance.now() / 1000 * 4.4;
        for (let i = 0; i < 14; i++) blob(Math.cos(t - i * .16) * .62, Math.sin(t - i * .16) * .62, .34, dark ? '#fff' : 'rgb(120, 122, 130)', sp * .42 * (1 - i / 14));
      }
      g.restore();
      halo.style.opacity = (a * (.15 + .85 * lv) + sp * .25).toFixed(3);
      still = m === 'on' && a < .01 && sp < .01 ? still + dt : 0;
      if (still > .2) off();
    });
    return off;
  });
</script>

<canvas class="lamp" bind:this={cv} style:width="{rx * 2}px" style:height="{ry * 2}px"></canvas>
<i class="halo" bind:this={halo} style:width="{rx * 3}px" style:height="{ry * 7}px"></i>

<style>
  .lamp, .halo { position: absolute; left: 0; top: 0; transform: translate(-50%, -50%); }
  .halo { transform: translate(-50%, -62%); opacity: 0; border-radius: 50%; filter: blur(7px);
    background: radial-gradient(closest-side, rgba(255, 255, 255, .34), transparent), linear-gradient(90deg, rgba(var(--lch), .5), rgba(var(--rch), .5));
    -webkit-mask-image: radial-gradient(closest-side, #000, transparent); mask-image: radial-gradient(closest-side, #000, transparent); mix-blend-mode: plus-lighter; }
  :global(.hpc:not(.dark)) .halo { mix-blend-mode: multiply; background: linear-gradient(90deg, rgba(var(--lch), .5), rgba(var(--rch), .5)); }
</style>
