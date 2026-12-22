<script>
  // 根：明暗、ios27 上下文（bridge 的玻璃控件靠它知道明暗与墨色模式）、两页叠放与推入动画、全局键盘。
  import { setContext, onMount } from 'svelte';
  import { spring, NAV_SPRING } from '@web/lib/motion.js';
  import { S, UI, hasSession } from './lib/store.svelte.js';
  import { hold } from './lib/level.js';
  import { send, go } from './lib/host.js';
  import TopBar from './parts/TopBar.svelte';
  import MainPage from './pages/Main.svelte';
  import SettingsPage from './pages/Settings.svelte';
  import DiagSheet from './parts/DiagSheet.svelte';

  const dark = $derived(!!S.app.dark);
  setContext('ios27', { get dark() { return dark; }, get ink() { return true; } });
  $effect(() => { document.documentElement.className = dark ? 'dark' : ''; document.documentElement.lang = S.app.lang; });

  // 设置页推入：一根弹簧（bridge 的 NAV_SPRING）同时推两页——主页往左让出四分之一并压暗，设置页从右缘进来。
  // 途中反向（Esc、再点一次）从当前位置接着走，不从头演。
  let mainEl = $state(), setEl = $state(), shadeEl = $state();
  let x = UI.page === 'settings' ? 1 : 0, run = null;
  function place(p) {
    x = p;
    if (!mainEl) return;
    const w = mainEl.offsetWidth || 420;
    mainEl.style.transform = p > .0005 ? `translate3d(${(-w * .26 * p).toFixed(2)}px,0,0)` : '';
    setEl.style.transform = `translate3d(${(w * (1 - p)).toFixed(2)}px,0,0)`;
    setEl.style.visibility = p > .0005 ? 'visible' : 'hidden';
    shadeEl.style.opacity = (p * (dark ? .5 : .16)).toFixed(3);
    shadeEl.style.visibility = p > .0005 ? 'visible' : 'hidden';
    mainEl.inert = p > .5 || UI.diag; setEl.inert = p <= .5 || UI.diag;
  }
  onMount(() => place(x));
  $effect(() => {
    const to = UI.page === 'settings' ? 1 : 0;
    if (!mainEl || Math.abs(to - x) < .0005) return;
    run?.cancel();
    const k = to ? NAV_SPRING.open : NAV_SPRING.close;
    run = spring({ from: x, to, ...k, restDist: .0006, restVel: .002, onUpdate: place });
  });

  // 诊断面板开着：底下两页不接键盘焦点（Tab 走不到面板后面去）
  $effect(() => { const d = UI.diag; if (mainEl) { mainEl.inert = x > .5 || d; setEl.inert = x <= .5 || d; } });
  // 主页被整个盖住（设置页推到位、诊断面板升上来）半秒后，声场 / 电平表 / 顶灯停画；一露出来立刻接着画
  $effect(() => {
    if (!(UI.page === 'settings' || UI.diag)) { hold(false); return; }
    const id = setTimeout(() => hold(true), 520);
    return () => clearTimeout(id);
  });

  // 键盘：空格＝开始 / 停止推流，上下＝音量 ±2，Esc＝关掉最上面那一层（输入框、滑块、分段自己要用的键不抢）
  function onkey(e) {
    if (e.defaultPrevented || e.ctrlKey || e.altKey || e.metaKey) return;
    const el = e.target, tag = el?.tagName;
    const typing = tag === 'INPUT' || tag === 'TEXTAREA' || el?.isContentEditable || el?.dataset?.keys === 'own';
    if (e.key === 'Escape') {
      if (UI.diag) { UI.diag = false; e.preventDefault(); }
      else if (UI.page === 'settings' && !typing) { go('main'); e.preventDefault(); }
      return;
    }
    if (typing || UI.page !== 'main' || UI.diag) return;
    const role = el?.getAttribute?.('role');
    if (e.key === ' ' && tag !== 'BUTTON' && role !== 'switch' && role !== 'radio') {
      if (S.session.canToggle) send('toggleStream');
      e.preventDefault();
    } else if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && role !== 'slider' && role !== 'radio' && role !== 'menuitem') {
      send('nudgeVolume', { d: e.key === 'ArrowUp' ? 2 : -2 });
      e.preventDefault();
    }
  }
</script>

<svelte:window onkeydown={onkey} />

<div class="hpc" class:dark class:session={hasSession()}>
  <div class="pg" bind:this={mainEl}><MainPage /></div>
  <div class="shade" bind:this={shadeEl}></div>
  <div class="pg over" bind:this={setEl}><SettingsPage /></div>
  <div class="botfade"></div>
  <TopBar />
  {#if UI.diag}<DiagSheet onclose={() => (UI.diag = false)} />{/if}
</div>

<style>
  .pg { position: absolute; inset: 0; background: var(--bg); }
  .pg.over { visibility: hidden; box-shadow: -1px 0 0 var(--i-sep); }
  /* 窗口底边：内容滚到这里化开，不是被窗框一刀切掉 */
  .botfade { position: absolute; left: 0; right: 0; bottom: 0; height: 22px; z-index: 50; pointer-events: none; background: linear-gradient(rgba(var(--bg-rgb), 0), rgba(var(--bg-rgb), .9)); }
  .shade { position: absolute; inset: 0; background: #000; opacity: 0; visibility: hidden; pointer-events: none; }
</style>
