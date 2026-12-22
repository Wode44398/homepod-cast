<script>
  // 延迟：五档，每档写着预计的端到端毫秒数；右上角是此刻的读数（推流中为实测）。
  // 自动校准（宿主的 LatencyScan）：入口在标题旁边，平时不另占一行；点开在下面展开说明、麦克风和按钮，跑起来时换成进度一行。
  import { liquidPress } from '@web/lib/liquid/press.js';
  import MorphMenu from '@web/components/ios27/MorphMenu.svelte';
  import { S, streaming } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t } from '../lib/i18n.js';
  import { grow, shrink } from '../ui/grow.js';
  import { portal } from '../ui/portal.js';
  import Choice from '../ui/Choice.svelte';
  import Digits from '../ui/Digits.svelte';
  import Icon from '../ui/Icon.svelte';
  const L = $derived(S.latency);
  const opts = $derived(L.options.map((o) => ({ value: o.frames, label: t('lat.' + o.key), sub: o.ms })));
  const cur = $derived(L.options.find((o) => o.frames === L.frames)), live = $derived(L.liveMs > 0);
  function pick(frames) { S.latency.frames = frames; send('setLatency', { frames }); }

  let open = $state(false), menu = $state(false), mic = $state(''), btn = $state(), was = false;
  const can = $derived(streaming() && (L.canCalibrate || L.calibrating));
  const inputs = $derived(S.source.endpoints.filter((e) => e.isCapture)), micName = $derived(inputs.find((e) => e.id === mic)?.name ?? t('cal.default'));
  const items = $derived([{ id: '', name: t('cal.default') }, ...inputs].map((e) => ({ label: e.name, checked: e.id === mic, onclick: () => (mic = e.id) })));
  $effect(() => { if (!can || L.calibrating) { open = false; menu = false; } if (mic && !inputs.some((e) => e.id === mic)) mic = ''; });
  // 跑完却没有结果（样本不足、取消）：把面板留在眼前，状态写在里面
  $effect(() => { const c = !!L.calibrating; if (was && !c && can && !L.calibrated) open = true; was = c; });
  // 矮窗口里展开后整页会变高：长完了把按钮那一行滚进来
  const seen = (node) => { const id = setTimeout(() => node.scrollIntoView({ block: 'nearest', behavior: 'smooth' }), 340); return { destroy() { clearTimeout(id); } }; };
  function onEsc(e) { if (e.key !== 'Escape' || e.defaultPrevented || !(menu || open)) return; if (menu) menu = false; else open = false; e.preventDefault(); e.stopPropagation(); }
</script>

<svelte:window onkeydowncapture={onEsc} />

<section class="grp">
  <div class="hd">
    <span class="ti">{t('lat.title')}
      {#if can && !L.calibrating}
        <button type="button" class="link cal" class:open aria-expanded={open} onclick={() => (open = !open)}>{L.calibrated ? L.calibrationStatus : t('cal.open')}<Icon name="chevron" size={12} stroke={2} /></button>
      {/if}
    </span>
    <span class="rd num" class:live><Digits text={t('lat.about', live ? L.liveMs : (cur?.ms ?? '—'))} /></span>
  </div>
  {#if opts.length}<Choice tall options={opts} value={L.frames} onchange={pick} label={t('lat.title')} />{/if}
  {#if L.calibrating}
    <div class="line tip" role="status" in:grow out:shrink><i class="spin"></i><span class="num st">{L.calibrationStatus}</span><button type="button" class="btn small" use:liquidPress onclick={() => send('cancelCalibration')}>{t('cal.cancel')}</button></div>
  {:else if open}
    <div class="panel" use:seen in:grow out:shrink>
      {#if L.calibrated}<p class="num strong">{t(L.acoustic ? 'cal.limit' : 'cal.estimated', L.floor)} · {t('cal.guard', L.guard, L.liveGuard)}</p>
      {:else if L.calibrationStatus}<p class="num strong">{L.calibrationStatus}</p>{/if}
      <p>{t('cal.explain')}</p>
      {#if inputs.length}
        <div class="one"><span>{t('cal.mic')}</span>
          <button type="button" class="pick" bind:this={btn} data-mm aria-haspopup="menu" aria-expanded={menu} onclick={() => (menu = !menu)}><span class="pv">{micName}</span><Icon name="updown" size={15} stroke={1.7} /></button></div>
      {/if}
      <div class="acts">
        {#if L.calibrated}<button type="button" class="btn small" use:liquidPress onclick={() => { open = false; send('resetCalibration'); }}>{t('cal.reset')}</button>{/if}
        <button type="button" class="btn small accent" use:liquidPress onclick={() => { open = false; send('calibrate', { mic }); }}>{t('cal.start')}</button>
      </div>
    </div>
  {:else}
    {#if cur?.experimental}<div class="line warn" in:grow out:shrink><Icon name="warn" size={14} /><span>{t('lat.warnExtreme')}</span></div>{/if}
    {#if L.goodNetworkHint && !L.calibrated}
      <div class="line tip" in:grow out:shrink><span>{t('lat.hintGood')}</span><button type="button" class="btn small" use:liquidPress onclick={() => send('applyLowLatency')}>{t('lat.apply')}</button></div>
    {/if}
  {/if}
</section>

<div class="port" use:portal><MorphMenu open={menu} anchor={btn} {items} warmOn="[data-mm]" onclose={() => (menu = false)} /></div>

<style>
  .ti { display: inline-flex; align-items: baseline; gap: 9px; min-width: 0; }
  .cal { margin: -4px 0; gap: 2px; min-width: 0; color: var(--i-label); }
  .cal :global(.ic) { align-self: center; opacity: .55; transition: transform 260ms var(--out); transform: rotate(90deg); }
  .cal.open :global(.ic) { transform: rotate(-90deg); }
  .rd { transition: color 240ms linear; } .rd.live { color: var(--i-label); }
  .line { display: flex; align-items: flex-start; gap: 6px; padding: 8px 4px 0; font-size: 12.5px; line-height: 18px; color: var(--i-label2); }
  .line.warn { color: var(--i-warn); } .line.warn :global(.ic) { margin-top: 2px; }
  .line.tip { align-items: center; justify-content: space-between; gap: 10px; }
  .st { flex: 1; min-width: 0; color: var(--i-label); }
  .panel { scroll-margin: 60px 0 28px; padding: 10px 4px 0; font-size: 12.5px; line-height: 18px; color: var(--i-label2); }
  .panel p { margin: 0 0 6px; } .strong { color: var(--i-label); }
  .one { display: flex; align-items: center; height: 34px; }
  .pick { flex: 1; min-width: 0; display: inline-flex; align-items: center; justify-content: flex-end; gap: 5px; height: 32px; padding: 0 4px 0 12px; border: 0; background: none; border-radius: 10px; color: var(--i-label); cursor: pointer; outline: none; }
  .pick:focus-visible { box-shadow: inset 0 0 0 1.5px var(--i-accent); }
  .pv { min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .acts { display: flex; justify-content: flex-end; gap: 8px; padding-top: 6px; }
  .port { display: contents; }
</style>
