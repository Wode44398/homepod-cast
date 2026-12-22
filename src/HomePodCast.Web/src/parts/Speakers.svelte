<script>
  // 搁板下面那一排名牌：和上面的实物一一对齐，也是键盘焦点所在。连不上的那台直接写出原因的短标签，点它在下面展开怎么改。
  import { liquidPress } from '@web/lib/liquid/press.js';
  import { S, UI } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t } from '../lib/i18n.js';
  import { slots, connect, reveal, Scroll } from '../lib/slots.svelte.js';
  import { grow, shrink } from '../ui/grow.js';
  import Icon from '../ui/Icon.svelte';

  const items = $derived(S.devices.items), s = $derived(slots());
  // 一台能连的都没有：不用点，直接把原因写出来
  const why = $derived(items.find((d) => d.id === UI.why) ?? (items.length && !items.some((d) => d.selectable) ? items[0] : null));
  const tag = (d) => (d.homeOnly ? t('badge.homeOnly') : d.password ? t('badge.password') : !d.ap2 && !d.selectable ? t('badge.ap1') : '');
  // 列只有九十来像素宽，型号写短：「HomePod（二代）」→「HomePod 二代」；全称在悬停提示里
  const brief = (m) => String(m ?? '').replace(/\s*（第?\s*([\d一二三四五]+)\s*代）/, ' $1代').replace(/\s*\((\d+)\w* generation\)/i, ' gen $1');
  function wheel(e) { if (!s.over) return; e.preventDefault(); Scroll.x = Math.max(0, Math.min(s.over, Scroll.x + (e.deltaX || e.deltaY))); }
</script>

<div class="sp">
  {#if items.length}
    <div class="names" onwheel={wheel}>
      {#each items as d, i (d.id)}
        <button type="button" class="pl" class:no={!d.selectable} class:hot={UI.hot === d.id} style:left="{s.x0 + s.col * i}px" style:width="{s.col}px"
          title={[d.name, d.model, d.address].filter(Boolean).join(' · ')} aria-expanded={d.selectable ? undefined : why?.id === d.id}
          onpointerenter={() => (UI.hot = d.id)} onpointerleave={() => (UI.hot = null)}
          onfocus={(e) => { reveal(i); if (e.currentTarget.matches(':focus-visible')) UI.hot = d.id; }} onblur={() => (UI.hot = null)} onclick={() => connect(d)}>
          <span class="nm">{d.name}</span>
          <span class="md" class:warn={!!tag(d)}>{tag(d) || brief(d.model)}</span>
        </button>
      {/each}
    </div>
    {#if why?.hint}<p class="why" in:grow out:shrink>{why.hint}</p>{/if}
  {:else if !S.devices.scanning}
    <div class="empty"><b>{t('dev.empty')}</b><span>{t('dev.emptyHint')}</span></div>
  {:else}
    <div class="empty"></div>
  {/if}
  {#if S.session.error}
    <div class="fail" role="alert" in:grow out:shrink>
      <Icon name="warn" size={17} />
      <p>{S.session.error}</p>
      {#if S.session.state === 'Failed'}<button type="button" class="btn small" use:liquidPress onclick={() => send('retry')}>{t('act.retry')}</button>{/if}
    </div>
  {/if}
</div>

<style>
  .names { position: relative; height: 58px; overflow: hidden; }
  .pl { position: absolute; top: 0; height: 58px; padding: 6px 2px 0; border: 0; background: none; display: flex; flex-direction: column; align-items: center; text-align: center; cursor: pointer; outline: none; transition: left 420ms var(--out); }
  .pl > span { max-width: 100%; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; transition: color 160ms linear; }
  .nm { font: 500 15px/21px var(--display); }
  .md { margin-top: 1px; font-size: 11.5px; line-height: 16px; color: var(--i-label2); }
  .md.warn { color: var(--i-warn); }
  .no .nm { color: var(--i-label3); }
  .pl:focus-visible .nm { text-decoration: underline; text-decoration-thickness: 1.5px; text-underline-offset: 4px; }
  .pl.hot:not(.no) .md { color: var(--i-label); }
  .why { margin: 0; padding: 2px 24px 8px; text-align: center; font-size: 12.5px; line-height: 18px; color: var(--i-label2); text-wrap: balance; user-select: text; -webkit-user-select: text; }
  .empty { height: 58px; display: flex; flex-direction: column; align-items: center; gap: 2px; padding: 4px 24px 0; text-align: center; }
  .empty b { font: 500 15px/21px var(--display); }
  .empty span { font-size: 12.5px; line-height: 18px; color: var(--i-label2); }
  .fail { display: flex; align-items: center; gap: 10px; margin: 6px 16px 4px; padding: 10px 10px 10px 14px; border-radius: 14px; background: color-mix(in srgb, var(--i-red) 11%, transparent); }
  .fail > :global(.ic) { color: var(--i-red); align-self: flex-start; margin-top: 2px; }
  .fail p { flex: 1; margin: 0; font-size: 13px; line-height: 19px; user-select: text; -webkit-user-select: text; }
</style>
