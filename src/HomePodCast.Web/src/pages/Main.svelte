<script>
  // 主页 = 一个房间 + 一面控制台。搁板以上是墙、光和设备实物；搁板前沿是电平表；以下是音量、延迟、音源，一屏看全。
  import { onMount } from 'svelte';
  import { cubicOut } from 'svelte/easing';
  import { spring } from '@web/lib/motion.js';
  import { S, UI, hasSession } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t, clock, signed } from '../lib/i18n.js';
  import { G, resize } from '../lib/stage.svelte.js';
  import Icon from '../ui/Icon.svelte';
  import Room from '../parts/Room.svelte';
  import Shelf from '../parts/Shelf.svelte';
  import Edge from '../parts/Edge.svelte';
  import Speakers from '../parts/Speakers.svelte';
  import Session from '../parts/Session.svelte';
  import VolumeBar from '../parts/VolumeBar.svelte';
  import Latency from '../parts/Latency.svelte';
  import Source from '../parts/Source.svelte';

  const on = $derived(hasSession());
  let page = $state(), front = $state();
  onMount(() => {
    const ro = new ResizeObserver(() => resize(page.clientWidth, page.clientHeight, front.offsetHeight));
    ro.observe(page); ro.observe(front);
    return () => ro.disconnect();
  });

  // 名牌 ↔ 会话：旧的当场脱离排版淡出，新的晚一拍升上来；外框高度由一根弹簧走过去，下面的控件平着推，不跳
  let swapEl = $state(), h = 0, want = 0, run = null;
  function setH(to) {
    if (!swapEl || Math.abs(to - want) < .5) return;
    want = to;
    if (!h) { h = to; swapEl.style.height = to + 'px'; return; }
    run?.cancel();
    run = spring({ from: h, to, stiffness: 250, damping: 29, restDist: .4, restVel: .5, onUpdate: (x) => { h = x; swapEl.style.height = x.toFixed(1) + 'px'; } });
  }
  function pane(node) {
    const ro = new ResizeObserver(() => { if (node.style.position !== 'absolute') setH(node.offsetHeight); });
    ro.observe(node);
    return { destroy() { ro.disconnect(); } };
  }
  function leave(node) {
    const s = node.style;
    s.top = '0'; s.left = '0'; s.width = node.offsetWidth + 'px'; s.position = 'absolute'; s.pointerEvents = 'none';
    return { duration: 160, css: (k) => `opacity:${k}` };
  }
  const enter = () => ({ delay: 140, duration: 420, easing: cubicOut, css: (k, u) => `opacity:${Math.min(1, k * 1.6)};transform:translateY(${u * 10}px)` });

  const sum = $derived(S.diag?.streaming ? t('diag.sum', clock(S.diag.elapsed), S.diag.rtxReq, signed(S.diag.drift)) : t('diag.idle'));
</script>

<div class="page main" bind:this={page} onscroll={(e) => { const y = e.currentTarget.scrollTop > 6; if (y !== UI.scrolled) UI.scrolled = y; }}>
  <div class="stage" style:height="{G.edge}px">
    <Room />
    <!-- 墙上的标题：只在挑设备时出现 -->
    <div class="wall" class:off={on} inert={on}>
      <h1>{t('dev.title')}</h1>
      {#if S.devices.scanning}<span class="scan"><i class="spin"></i>{t('dev.scanning')}</span>
      {:else}<button type="button" class="link" onclick={() => send('rescan')}><Icon name="refresh" size={14} />{t('dev.rescan')}</button>{/if}
    </div>
    <Shelf />
  </div>
  <div class="front" bind:this={front}>
    <Edge />
    <div class="swap" bind:this={swapEl}>
      {#if on}<div use:pane in:enter out:leave><Session /></div>
      {:else}<div use:pane in:enter out:leave><Speakers /></div>{/if}
    </div>
    <div class="gap"></div>
    <VolumeBar />
    <Latency />
    <Source />
    <button type="button" class="diag" onclick={() => (UI.diag = true)}>
      <span class="nm">{t('diag.title')}</span><span class="sm num">{sum}</span><Icon name="chevron" size={14} stroke={1.8} />
    </button>
  </div>
</div>

<style>
  .page.main { padding: 0; }
  .page.main::-webkit-scrollbar { width: 0; }   /* 墙要铺到窗口右缘，不给滚动条让位；矮窗口里靠底边的渐隐提示还有内容 */
  .stage { position: relative; overflow: hidden; }
  .front { position: relative; z-index: 1; padding-bottom: 12px; background: linear-gradient(90deg, var(--bg), transparent 96px, transparent calc(100% - 96px), var(--bg)), var(--front); }
  .swap { position: relative; }
  .gap { height: 12px; }
  .wall { position: absolute; z-index: 1; left: 20px; right: 16px; top: 62px; display: flex; align-items: center; justify-content: space-between; transition: opacity 260ms linear 120ms, transform 520ms var(--out) 120ms; }
  .wall.off { opacity: 0; transform: translateY(-8px); transition: opacity 140ms linear, transform 300ms var(--in); }
  .wall h1 { margin: 0; font: 500 23px/30px var(--display); }
  .scan { display: inline-flex; align-items: center; gap: 7px; font-size: 13px; line-height: 18px; color: var(--i-label2); }
  .scan :global(.spin) { width: 11px; height: 11px; }
  .wall .link { margin: 0; }

  .diag { display: flex; align-items: center; gap: 10px; width: calc(100% - 24px); margin: 12px 12px 0; height: 38px; padding: 0 8px; border: 0; border-radius: 12px; background: none; text-align: left; cursor: pointer; outline: none; font-size: 13px; color: var(--i-label2); transition: background-color 120ms linear, color 120ms linear; }
  .diag:hover { background: var(--i-press); color: var(--i-label); }
  .diag:focus-visible { box-shadow: inset 0 0 0 1.5px var(--i-accent); }
  .nm { flex: none; }
  @media (max-height: 660px) { .gap { height: 6px; } .diag { margin-top: 5px; height: 34px; } .front { padding-bottom: 5px; } }
  .sm { flex: 1; min-width: 0; text-align: right; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .diag :global(.ic) { opacity: .6; transition: transform 240ms var(--out); }
  .diag:hover :global(.ic) { transform: translateX(2px); }
</style>
