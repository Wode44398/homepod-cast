<script>
  // 搁板上的设备。没连接时，扫到的扬声器按真实的相对大小一字排开；点中一台，它走到中央变大、亮灯，其余的往两边退场；
  // 断开时原路回去。一台设备从头到尾是同一件东西，不换图形。
  // 这里只画实物（指针也点得动）；名字、型号和键盘焦点在搁板下面那一排按钮上（parts/Speakers.svelte），两边共用 UI.hot。
  import { S, UI, hasSession, streaming } from '../lib/store.svelte.js';
  import { L, onFrame } from '../lib/level.js';
  import { G, BEAM, DEPTH, heroScale } from '../lib/stage.svelte.js';
  import { FRAME, art, shape, modelOf } from '../lib/devices.js';
  import { slots, connect } from '../lib/slots.svelte.js';
  import Lamp from './Lamp.svelte';

  const W0 = 300, PX = W0 / FRAME[0];                    // 素材按 300 宽摆，再整体缩放
  const on = $derived(hasSession());
  const list = $derived.by(() => {
    const cur = S.session.device, a = S.devices.items.slice();
    if (cur && !a.some((d) => d.id === cur.id)) a.push({ ...cur, selectable: true });
    return a;
  });
  const sel = $derived(on ? S.session.device?.id : null);
  function place(d) {
    const m = modelOf(d), s = slots();
    if (d.id === sel) return { x: G.w / 2, k: heroScale(m) / PX, o: 1 };
    const i = S.devices.items.findIndex((x) => x.id === d.id), x = s.x(Math.max(0, i));
    if (sel == null) return { x, k: s.mm / PX, o: 1 };
    const j = S.devices.items.findIndex((v) => v.id === sel), dir = i < j ? -1 : 1;
    return { x: x + dir * 150, k: s.mm / PX * .86, o: 0 };
  }

  // 声音的光打在机身两侧；扫描的光束经过时，机身也被它扫亮一下
  const els = {};
  const reg = (node, id) => { els[id] = node; return { destroy() { delete els[id]; } }; };
  function rims(l, r, at) {
    for (const id in els) {
      const e = els[id], a = id === String(sel) ? 1 : 0;
      let x = l * a, y = r * a;
      if (BEAM.a > .01) { const d = (BEAM.x - at(id)) / 66; x += BEAM.a * .8 * Math.exp(-((d + .55) ** 2)); y += BEAM.a * .8 * Math.exp(-((d - .55) ** 2)); }
      e.children[0].style.opacity = x.toFixed(3); e.children[1].style.opacity = y.toFixed(3);
    }
  }
  $effect(() => {
    const live = streaming(), scan = S.devices.scanning && !on;
    if (!live && !scan) { const t = setTimeout(() => rims(0, 0, () => 0), 60); return () => clearTimeout(t); }
    const s = slots(), xs = Object.fromEntries(S.devices.items.map((d, i) => [d.id, s.x(i)]));
    const cap = S.app.dark ? 1 : .8, f = (v) => cap * Math.min(1, .06 + Math.pow(v, .72) * 1.5);
    return onFrame(() => (live ? rims(f(L.l), f(L.r), () => 0) : rims(0, 0, (id) => xs[id] ?? -999)));
  });
</script>

<div class="shelf" class:on class:live={streaming()} style:height="{G.edge}px" aria-hidden="true">
  {#each list as d (d.id)}
    {@const m = modelOf(d)}{@const p = place(d)}{@const g = shape(m)}{@const a = art(m, S.app.dark)}{@const H0 = FRAME[1] * PX}
    <div class="dev" class:sel={d.id === sel} class:hot={!on && UI.hot === d.id && d.selectable} class:no={!d.selectable} data-model={m}
      style:bottom="{DEPTH - (1 - g.foot[1]) * H0}px"
      style:transform="translateX({(p.x - G.w / 2).toFixed(1)}px) scale({p.k.toFixed(4)})" style:transform-origin="50% {g.foot[1] * 100}%" style:opacity={p.o}
      style:width="{W0}px" style:height="{H0}px">
      <div class="enter">
        <img src={a.base} alt="" draggable="false" />
        <div class="rims" use:reg={d.id} style:--rim="url({a.rim})"><i class="l"></i><i class="r"></i></div>
        {#if g.disc}
          <div class="disc" style:left="{g.disc.cx * 100}%" style:top="{g.disc.cy * 100}%">
            {#if d.id === sel}<Lamp rx={g.disc.rx * W0} ry={g.disc.ry * H0} />
            {:else}<i class="wake" style:width="{g.disc.rx * W0 * 2}px" style:height="{g.disc.ry * H0 * 2}px"></i>{/if}
          </div>
        {/if}
      </div>
      <!-- 点得动的范围只有机身，不是整个取景框 -->
      <!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events -->
      {#if !on}<span class="hit" style:left="{g.box[0] * 100}%" style:top="{g.box[1] * 100}%" style:width="{(g.box[2] - g.box[0]) * 100}%" style:height="{(g.box[3] - g.box[1]) * 100}%"
        onpointerenter={() => (UI.hot = d.id)} onpointerleave={() => (UI.hot = null)} onclick={() => connect(d)}></span>{/if}
    </div>
  {/each}
</div>

<style>
  .shelf { position: absolute; left: 0; right: 0; top: 0; overflow: hidden; pointer-events: none; }
  /* 走位用一根临界偏软的弹簧（linear() 采样），中途改主意从当前位置接着走 */
  .dev { position: absolute; left: 50%; margin-left: -150px; transition: transform 820ms var(--spring), opacity 260ms linear; }
  .shelf:not(.on) .dev { transition: transform 720ms var(--spring), opacity 420ms linear 120ms; }
  .dev.sel { z-index: 2; }
  .enter { position: absolute; inset: 0; isolation: isolate; animation: land 620ms var(--out) backwards; }
  @keyframes land { from { opacity: 0; transform: translateY(-14px); } }
  img { position: absolute; inset: 0; width: 100%; height: 100%; display: block; transition: filter 320ms linear, opacity 320ms linear; }
  .no img { opacity: .38; }
  .hot img { filter: brightness(1.22); }
  :global(.hpc:not(.dark)) .hot img { filter: brightness(1.03); }

  .rims { position: absolute; inset: 0; mix-blend-mode: plus-lighter; }
  .rims i { position: absolute; inset: 0; opacity: 0; background: rgb(var(--lch)); -webkit-mask: var(--rim) 0 0 / 100% 100% no-repeat; mask: var(--rim) 0 0 / 100% 100% no-repeat; }
  .rims .r { background: rgb(var(--rch)); transform: scaleX(-1); }
  .shelf:not(.on) .rims i { background: rgb(var(--beam)); }
  :global(.hpc:not(.dark)) .rims { mix-blend-mode: multiply; }

  .disc { position: absolute; width: 0; height: 0; }
  .wake { position: absolute; left: 0; top: 0; transform: translate(-50%, -50%); border-radius: 50%; opacity: 0; transition: opacity 260ms linear;
    background: radial-gradient(closest-side, rgba(255, 255, 255, .85), rgba(255, 255, 255, .22) 70%, rgba(255, 255, 255, .06)); }
  :global(.hpc:not(.dark)) .wake { background: radial-gradient(closest-side, rgba(255, 170, 120, .5), rgba(140, 165, 255, .28) 75%, transparent); }
  .hot .wake { opacity: 1; }
  .hit { position: absolute; pointer-events: auto; cursor: pointer; border-radius: 30%; }
  .no .hit { cursor: default; }
</style>
