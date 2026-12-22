<script>
  // 音源：系统声音 / 指定设备 / 指定应用。后两种多出一行选择，点开是从这一行长出来的液态菜单（bridge 的 MorphMenu）；右上角是此刻的采集格式。
  import { slide } from 'svelte/transition';
  import Choice from '../ui/Choice.svelte';
  import MorphMenu from '@web/components/ios27/MorphMenu.svelte';
  import { S } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t } from '../lib/i18n.js';
  import { portal } from '../ui/portal.js';
  import Icon from '../ui/Icon.svelte';

  const kinds = $derived(S.source.options
    .filter((o) => o.enabled && o.kind !== 'LocalFile' && (o.kind !== 'SpecificProcess' || S.source.processSupported))
    .map((o) => ({ value: o.kind, label: t('src.' + o.kind) })));
  const kind = $derived(S.source.kind);
  const outs = $derived(S.source.endpoints.filter((e) => !e.isCapture));
  const ep = $derived(outs.find((e) => e.id === S.source.endpointId));
  const app = $derived(S.source.sessions.find((x) => x.pid === S.source.pid));
  const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const items = $derived(kind === 'SpecificDevice'
    ? outs.map((e) => ({ label: e.name, detail: e.isDefault ? t('src.default') : '', checked: e.id === S.source.endpointId, onclick: () => send('setEndpoint', { id: e.id }) }))
    : kind === 'SpecificProcess'
      ? S.source.sessions.map((x) => ({
        label: x.name, detail: x.title || '', checked: x.pid === S.source.pid,
        icon: x.icon ? `<img src="data:image/png;base64,${esc(x.icon)}" width="21" height="21" alt="">` : '',
        onclick: () => send('setProcess', { pid: x.pid }),
      }))
      : []);
  const shown = $derived(kind === 'SpecificDevice' ? (ep?.name ?? t('src.pick')) : (app?.name ?? t(S.source.sessions.length ? 'src.pick' : 'src.none')));
  let btn = $state(), open = $state(false);
  function pick(k) { open = false; S.source.kind = k; send('setSource', { kind: k }); }
  // Esc：先收菜单（抢在全局键盘处理之前）
  function onEsc(e) { if (open && e.key === 'Escape' && !e.defaultPrevented) { open = false; e.preventDefault(); e.stopPropagation(); btn?.focus(); } }
</script>

<svelte:window onkeydowncapture={onEsc} />

<section class="grp">
  <div class="hd"><span>{t('src.title')}</span>{#if S.source.detail}<span class="fmt num" title={S.source.detail}>{S.source.detail}</span>{/if}</div>
  {#if kinds.length}<Choice options={kinds} value={kind} onchange={pick} label={t('src.title')} />{/if}
  {#if kind === 'SpecificDevice' || kind === 'SpecificProcess'}
    <div class="one" transition:slide={{ duration: 280 }}>
      <span class="lbl">{t(kind === 'SpecificDevice' ? 'src.device' : 'src.app')}</span>
      <button type="button" class="pick" bind:this={btn} data-mm disabled={!items.length} aria-haspopup="menu" aria-expanded={open} onclick={() => (open = !open)}>
        <span class="pv">{shown}</span><Icon name="updown" size={16} stroke={1.7} />
      </button>
    </div>
  {/if}
</section>

<div class="port" use:portal>
  <MorphMenu {open} anchor={btn} {items} warmOn="[data-mm]" onclose={() => (open = false)} />
</div>

<style>
  .fmt { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; user-select: text; -webkit-user-select: text; }
  .one { display: flex; align-items: center; height: 42px; padding: 6px 0 0 4px; font-size: 14px; }
  .lbl { flex: none; }
  .pick { flex: 1; min-width: 0; display: inline-flex; align-items: center; justify-content: flex-end; gap: 5px; height: 36px; padding: 0 6px 0 12px; border: 0; background: none; border-radius: 11px;
    color: var(--i-label2); cursor: pointer; outline: none; transition: color 120ms linear; }
  .pick:hover:not(:disabled) { color: var(--i-label); }
  .pick:focus-visible { box-shadow: inset 0 0 0 1.5px var(--i-accent); }
  .pick:disabled { cursor: default; color: var(--i-label3); }
  .pv { min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; text-align: right; }
  .port { display: contents; }
</style>
