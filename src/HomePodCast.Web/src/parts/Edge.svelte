<script>
  // 搁板前沿 = 电平表。从正中往两边走：左声道往左、右声道往右，刻度按 −60…0 dB 线性铺开。
  // 实心段是均方根，细线是峰值（冲上去停 1.2 秒再落），两端的字母在削波时变红 2 秒。逐帧只写 transform / opacity。
  import { S, streaming } from '../lib/store.svelte.js';
  import { L, onFrame, dbPos } from '../lib/level.js';
  import { t } from '../lib/i18n.js';

  let root = $state();
  const CH = [{ k: 'l', p: 'lp', n: 'L' }, { k: 'r', p: 'rp', n: 'R' }], els = [{}, {}];
  const hold = [{ v: 0, t: 0, clip: 0 }, { v: 0, t: 0, clip: 0 }];
  const TICKS = [-40, -20];
  let off = null, idle = 0;

  function tick(dt, now) {
    let quiet = true;
    for (let i = 0; i < 2; i++) {
      const e = els[i], h = hold[i], dir = i ? 1 : -1;
      const rms = dbPos(L[CH[i].k]), pk = dbPos(L[CH[i].p]);
      if (pk >= h.v) { h.v = pk; h.t = now; } else if (!streaming()) h.v = Math.max(pk, h.v - dt * 2.4); else if (now - h.t > 1.2) h.v = Math.max(pk, h.v - dt * .45);
      if (L[CH[i].p] >= 1) h.clip = now;
      e.fill.style.transform = e.spill.style.transform = `scaleX(${rms.toFixed(4)})`;
      e.spill.style.opacity = (Math.pow(L[CH[i].k], .7) * 1.5).toFixed(3);
      e.peak.style.transform = `translateX(${(dir * h.v * e.w).toFixed(2)}px)`;
      e.peak.style.opacity = h.v > .004 ? '1' : '0';
      e.name.classList.toggle('clip', h.clip > 0 && now - h.clip < 2);
      if (rms > .001 || h.v > .001) quiet = false;
    }
    idle = quiet ? idle + dt : 0;
    if (!streaming() && idle > .4) { off?.(); off = null; }
  }
  function measure() { for (const e of els) if (e.half) e.w = e.half.clientWidth; }
  $effect(() => {
    if (!root) return;
    const ro = new ResizeObserver(measure);
    ro.observe(root); measure();
    return () => { ro.disconnect(); off?.(); off = null; };
  });
  $effect(() => { if (streaming() && !off && root) { idle = 0; off = onFrame(tick); } });
</script>

<div class="edge" class:live={streaming()} bind:this={root} role="img" aria-label={t('meter.title')}>
  {#each CH as c, i (c.k)}
    <div class="half {c.k}" bind:this={els[i].half}>
      <i class="spill" bind:this={els[i].spill}></i>
      <i class="fill" bind:this={els[i].fill}></i>
      <i class="peak" bind:this={els[i].peak}></i>
      {#each TICKS as db (db)}<span class="db num" style:--p={(db + 60) / 60}>{String(db).replace('-', '−')}</span>{/each}
      <span class="nm" bind:this={els[i].name} title={t('meter.clip')}>{c.n}</span>
    </div>
  {/each}
</div>

<style>
  .edge { position: relative; height: 24px; display: grid; grid-template-columns: 1fr 1fr; }
  /* 搁板的棱：一条受光的细线 */
  .edge::before { content: ''; position: absolute; left: 0; right: 0; top: 0; height: 1px; background: linear-gradient(90deg, transparent, var(--lip) 90px, var(--lip) calc(100% - 90px), transparent); }
  .half { position: relative; }
  .half.l { margin-left: 18px; } .half.r { margin-right: 18px; }
  .fill, .spill { position: absolute; left: 0; right: 0; top: -1px; height: 2.5px; border-radius: 2px; transform: scaleX(0); }
  .l .fill, .l .spill { transform-origin: 100% 50%; background: linear-gradient(270deg, rgb(var(--mid)), rgb(var(--lch))); }
  .r .fill, .r .spill { transform-origin: 0 50%; background: linear-gradient(90deg, rgb(var(--mid)), rgb(var(--rch))); }
  .spill { height: 12px; top: 0; border-radius: 0 0 50% 50%; filter: blur(7px); opacity: 0; }
  .peak { position: absolute; top: -2.5px; width: 1.5px; height: 5.5px; border-radius: 1px; background: var(--i-label); opacity: 0; }
  .l .peak { right: 0; } .r .peak { left: 0; }
  .db, .nm { position: absolute; top: 9px; font-size: 10px; line-height: 12px; letter-spacing: .01em; color: var(--i-label3); opacity: 0; transition: opacity 300ms linear; }
  .l .db { right: calc(var(--p) * 100%); transform: translateX(50%); } .r .db { left: calc(var(--p) * 100%); transform: translateX(-50%); }
  .nm { font-weight: 600; opacity: 0; } .l .nm { left: 0; } .r .nm { right: 0; }
  .live .db, .live .nm { opacity: 1; }
  .nm:global(.clip) { color: var(--i-red); }
</style>
