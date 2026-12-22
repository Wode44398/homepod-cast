<script>
  // 当前会话：左边是哪台、什么状态，右边一枚主键（开始 / 停止）和「断开」。
  import { liquidPress } from '@web/lib/liquid/press.js';
  import { S, streaming } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t, clock } from '../lib/i18n.js';
  import { grow, shrink } from '../ui/grow.js';
  import Icon from '../ui/Icon.svelte';
  import Digits from '../ui/Digits.svelte';

  const dev = $derived(S.session.device), st = $derived(S.session.state), live = $derived(streaming());
  const busy = $derived(st === 'Pairing' || st === 'Reconnecting');
  const again = $derived(!!S.session.error && !S.session.canToggle);
</script>

<div class="se">
  <div class="who">
    <h1 title={[dev?.name, dev?.model, dev?.address].filter(Boolean).join(' · ')}>{dev?.name ?? ''}</h1>
    <div class="stt" class:warn={st === 'Reconnecting' || st === 'Preempted'} role="status">
      {#if busy}<i class="spin"></i>{:else if st === 'Preempted'}<Icon name="warn" size={14} />{/if}
      <span class="tx">{S.session.text}</span>
      {#if live && S.diag?.elapsed}<span class="el num"><Digits text={clock(S.diag.elapsed)} /></span>
      {:else if !busy && dev?.model}<span class="md">{dev.model}</span>{/if}
    </div>
  </div>
  <button type="button" class="btn quiet" use:liquidPress onclick={() => send('disconnect')}>{t('act.disconnect')}</button>
  {#if again}
    <button type="button" class="btn accent" use:liquidPress onclick={() => send('retry')}>{t('act.retry')}</button>
  {:else}
    <button type="button" class="main" class:live use:liquidPress disabled={!S.session.canToggle} aria-label={t(live ? 'act.stop' : 'act.start')} title={t(live ? 'act.stop' : 'act.start')} onclick={() => send('toggleStream')}>
      <svg viewBox="0 0 24 24" width="24" height="24" aria-hidden="true"><path class="pp" d={live ? 'M7.5 7.5 L16.5 7.5 L16.5 16.5 L7.5 16.5 Z' : 'M8.5 6 L19 12 L19 12 L8.5 18 Z'} /></svg>
    </button>
  {/if}
</div>
{#if S.session.error}<p class="err" in:grow out:shrink>{S.session.error}</p>{/if}

<style>
  .se { height: 58px; padding: 0 16px 0 20px; display: flex; align-items: center; gap: 10px; }
  .who { flex: 1; min-width: 0; }
  h1 { margin: 0; font: 500 23px/29px var(--display); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .stt { display: flex; align-items: center; gap: 7px; height: 20px; font-size: 13px; line-height: 20px; color: var(--i-label2); white-space: nowrap; }
  .stt.warn { color: var(--i-warn); }
  .stt :global(.spin) { width: 11px; height: 11px; }
  .tx { flex: none; }
  .el { color: var(--i-label); }
  .md { min-width: 0; overflow: hidden; text-overflow: ellipsis; color: var(--i-label3); }
  .quiet { height: 36px; padding: 0 15px; border-radius: 18px; font-size: 14px; font-weight: 500; }
  .btn.accent { height: 44px; }
  /* 主键：整个界面唯一一块实心的亮面 */
  .main { position: relative; isolation: isolate; flex: none; width: 50px; height: 50px; border: 0; padding: 0; border-radius: 50%; display: grid; place-items: center; cursor: pointer; outline: none;
    background: var(--i-accent); color: var(--i-on-accent); box-shadow: var(--key); transition: opacity 200ms linear, box-shadow 200ms linear; }
  .main:disabled { opacity: .35; cursor: default; }
  .main:focus-visible { box-shadow: 0 0 0 2px var(--bg), 0 0 0 4px var(--i-accent); }
  .pp { fill: currentColor; stroke: currentColor; stroke-width: 2.4; stroke-linejoin: round; transition: d 320ms var(--out); }
  .err { margin: 0; padding: 0 20px 8px; font-size: 13px; line-height: 18px; color: var(--i-red); user-select: text; -webkit-user-select: text; }
</style>
