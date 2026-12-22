<script>
  // 诊断面板：bridge 的玻璃表单页（从底下升上来，可下滑关闭）。
  // 最上面是缓冲提前量此刻的读数和近 60 秒走势，下面三组键值（传输 / 时钟 / 链路）、最近事件、导出。
  // 数字每秒在变：只有变了的那几位换（ui/Digits），没在推流、还没有数据的项显示「—」。
  import Sheet from '@web/components/ios27/Sheet.svelte';
  import { liquidPress } from '@web/lib/liquid/press.js';
  import { S } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t, num, signed } from '../lib/i18n.js';
  import { grow, shrink } from '../ui/grow.js';
  import Icon from '../ui/Icon.svelte';
  import Digits from '../ui/Digits.svelte';
  import LeadChart from './LeadChart.svelte';

  let { onclose } = $props();
  let root = $state();

  const NA = '—';
  const d = $derived(S.diag);
  const on = $derived(!!d?.streaming);
  const int = (n) => (n < 0 ? '−' : '') + Math.abs(Math.round(n || 0)).toLocaleString('en-US');
  const lead = $derived(d ? (d.bufActual ?? d.queueActual ?? 0) : 0);
  const target = $derived(d ? (d.bufTarget ?? d.queueTarget ?? 0) : 0);
  const count = (n) => (d && (on || n > 0) ? num(n) : NA);     // 计数：停流后还留着的照显，全是 0 就不摆一排 0
  const around = (key) => t(key, '\u0001').split('\u0001');    // 「{0} 秒前」拆成数字前后两截，数字那截单独滚动

  const groups = $derived.by(() => {
    const [agoPre, agoPost] = around('diag.secAgo');
    return [
      { title: t('diag.g.stream'), rows: [
        { k: t('diag.packets'), v: count(d?.packets), roll: true },
        { k: t('diag.frames'), v: count(d?.frames), roll: true },
        { k: t('diag.rtxPair'), v: on ? `${num(d.rtxReq)} / ${num(d.rtxAns)}` : NA, roll: true },
        { k: t('diag.rtt'), v: on ? int(d.rtt) : NA, post: on ? ' ms' : '', roll: true },
      ] },
      { title: t('diag.g.clock'), rows: [
        { k: t('diag.drift'), v: on ? signed(d.drift, 1) : NA, post: on ? ' ppm' : '', roll: true },
        { k: t('diag.ratio'), v: on ? Number(d.ratio).toFixed(6) : NA, roll: true },
        on && d.timingAgeMs >= 0
          ? { k: t('diag.timing'), pre: agoPre, v: (d.timingAgeMs / 1000).toFixed(1), post: agoPost, roll: true }
          : { k: t('diag.timing'), v: NA },
      ] },
      { title: t('diag.g.link'), rows: [
        { k: t('diag.key'), v: d ? t(d.key ? 'diag.keyOk' : 'diag.keyNo') : NA, plain: true },
        { k: t('diag.address'), v: S.session.device?.address || NA },
        { k: t('diag.receiver'), v: d?.agent ? [d.agent, d.model].filter(Boolean).join(' · ') : NA, wrap: true },
        { k: t('diag.capture'), v: d?.backend || NA, wrap: true, plain: true },
        { k: t('diag.loss'), v: on ? `${num(d.padded)} / ${num(d.dropped)} / ${num(d.discont)}` : NA, roll: true },
        { k: t('diag.reconnects'), v: count(d?.reconnects), roll: true },
        { k: t('diag.sendErr'), v: count(d?.sendErrors), roll: true },
      ] },
    ];
  });

  // 事件行：开头的时刻拆出来用次要色
  const events = $derived((d?.events ?? []).map((line) => { const m = /^(\d{1,2}:\d{2}(?::\d{2})?)\s+(.*)$/.exec(line); return m ? { at: m[1], text: m[2] } : { at: '', text: line }; }));

  // 导出：点下去到宿主回话之间按钮转圈；路径按分隔符分段，长路径在斜杠处折行
  let busy = $state(false), asked = null, timer = 0;
  function doExport() {
    if (busy) return;
    busy = true; asked = S.diag;
    send('exportDiag');
    clearTimeout(timer);
    timer = setTimeout(() => (busy = false), 8000);
  }
  $effect(() => { if (busy && S.diag !== asked && S.diag?.exportedPath) { busy = false; clearTimeout(timer); } });
  const segs = (p) => String(p ?? '').split(/(?<=[\\/])/);

  // Esc：走表单页自己的收起（点压暗层那条路，带退场动画），不让外层当场卸掉
  function esc(e) {
    if (e.key !== 'Escape' || e.defaultPrevented) return;
    const dim = root?.querySelector('.sh-dim');
    if (!dim) return;
    e.preventDefault();
    dim.click();
  }
</script>

<svelte:window onkeydowncapture={esc} />

<div class="dx" bind:this={root}>
  <Sheet title={t('diag.title')} {onclose} closeLabel={t('win.close')}>
    <section class="blk" style:--i={0}>
      <div class="gc lead" class:idle={!on}>
        <div class="lead-h">
          <span class="cap">{t('diag.chart')}</span>
          <span class="tg"><i class="dash" aria-hidden="true"></i>{t('diag.target')}<span class="mono">{d ? int(target) + ' ms' : NA}</span></span>
        </div>
        <div class="lead-v"><span class="big"><Digits text={on ? int(lead) : NA} /></span><span class="unit">ms</span></div>
        <LeadChart history={d?.history ?? []} {target} live={on} dark={!!S.app.dark} empty={on ? '' : t('diag.idle')} />
      </div>
    </section>

    {#each groups as gp, gi (gi)}
      <section class="blk" style:--i={gi + 1}>
        <h3 class="gh">{gp.title}</h3>
        <dl class="gc">
          {#each gp.rows as r, ri (ri)}
            <div class="kv">
              <dt>{r.k}</dt>
              <dd class:mono={!r.plain || r.v === NA} class:wrap={r.wrap} class:na={r.v === NA}>{#if r.pre}<span class="u">{r.pre}</span>{/if}{#if r.roll}<Digits text={r.v} />{:else}{r.v}{/if}{#if r.post}<span class="u">{r.post}</span>{/if}</dd>
            </div>
          {/each}
        </dl>
      </section>
    {/each}

    <section class="blk" style:--i={4}>
      <h3 class="gh">{t('diag.events')}</h3>
      <div class="gc ev">
        {#each events as e, i (i + e.at + e.text)}
          <div class="ln">{#if e.at}<span class="at mono">{e.at}</span>{/if}<span>{e.text}</span></div>
        {:else}
          <div class="none">{t('diag.noEvents')}</div>
        {/each}
      </div>
    </section>

    <section class="blk ex" style:--i={5}>
      <button type="button" class="btn exb" use:liquidPress disabled={busy} onclick={doExport}>
        {#if busy}<i class="spin"></i>{:else}<Icon name="share" size={18} />{/if}{t('diag.export')}
      </button>
      {#if d?.exportedPath}
        <div class="done" in:grow out:shrink>
          <span class="ok"><Icon name="check" size={15} stroke={2.1} />{t('diag.exported')}</span>
          <span class="path mono">{#each segs(d.exportedPath) as s, i (i)}<span>{s}</span>{/each}</span>
        </div>
      {/if}
    </section>
  </Sheet>
</div>

<style>
  .dx { display: contents; }
  .dx :global(.sh-body) { scrollbar-width: none; }

  /* 表单页升到位的途中，里面的块一组接一组落定 */
  .blk { margin-bottom: 20px; animation: dx-in 520ms var(--out) backwards; animation-delay: calc(150ms + var(--i) * 45ms); }
  .blk:last-child { margin-bottom: 6px; }
  @keyframes dx-in { from { opacity: 0; transform: translateY(18px); } }

  /* 玻璃上的分组卡（bridge 表单页里的白色分组：--i-list 底、圆角 20、半像素发丝线），小节标题留在玻璃上 */
  .gc { margin: 0; border-radius: 20px; background: var(--i-list); box-shadow: inset 0 0 0 .5px var(--i-label4); }
  .gh { margin: 0; padding: 0 16px 7px; font-size: 13px; line-height: 18px; font-weight: 400; color: var(--i-label2); }

  .lead { padding: 14px 6px 4px 16px; }
  .lead-h { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding-right: 10px; font-size: 13px; line-height: 18px; color: var(--i-label2); }
  .cap { min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .tg { flex: none; display: inline-flex; align-items: center; gap: 6px; }
  .tg .mono { font-size: 12.5px; color: var(--i-label); margin-left: 1px; }
  .dash { width: 16px; height: 0; border-top: 1px dashed var(--i-label2); }
  .lead-v { display: flex; align-items: baseline; gap: 5px; margin-top: 3px; user-select: text; -webkit-user-select: text; cursor: text; }
  .big { font: 600 30px/36px var(--display); letter-spacing: -.02em; transition: color 200ms linear; }
  .idle .big, .idle .unit { color: var(--i-label3); }
  .unit { font-size: 14px; line-height: 20px; color: var(--i-label2); transition: color 200ms linear; }

  .kv { position: relative; display: flex; align-items: center; justify-content: space-between; gap: 16px; min-height: 42px; padding: 8px 16px; font-size: 15px; line-height: 20px; }
  .kv + .kv::before { content: ''; position: absolute; left: 16px; right: 0; top: 0; height: .5px; background: var(--i-label4); }
  dt { flex: none; max-width: 62%; color: var(--i-label2); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  dd { margin: 0; min-width: 0; text-align: right; font-size: 13.5px; white-space: nowrap; user-select: text; -webkit-user-select: text; cursor: text; transition: color 200ms linear; }
  dd.wrap { white-space: normal; overflow-wrap: anywhere; }
  dd.na { color: var(--i-label3); }
  dd:not(.mono) { font-size: 15px; }
  /* 单位（ms、ppm、秒前）：正文字体、次要色，让数字自己站前面 */
  .u { font-family: var(--sans); font-size: 13px; color: var(--i-label2); white-space: pre; }

  .ev { padding: 11px 16px; font-size: 13px; line-height: 20px; user-select: text; -webkit-user-select: text; cursor: text; }
  .ln { display: flex; gap: 12px; }
  .ln > span:last-child { min-width: 0; overflow-wrap: anywhere; }
  .at { flex: none; font-size: 12px; color: var(--i-label2); }
  .none { color: var(--i-label2); user-select: none; -webkit-user-select: none; cursor: default; }

  .ex { display: flex; flex-direction: column; }
  .btn.exb { align-self: stretch; background: var(--i-btn); }
  .btn.exb:hover:not(:disabled) { background: color-mix(in srgb, var(--i-label) 7%, var(--i-btn)); }
  .exb :global(.spin) { width: 15px; height: 15px; }
  .done { display: flex; flex-direction: column; gap: 3px; padding: 12px 16px 0; font-size: 13px; line-height: 18px; }
  .ok { display: inline-flex; align-items: center; gap: 5px; color: var(--i-ok); font-weight: 600; }
  .path { font-size: 12px; line-height: 17px; color: var(--i-label2); user-select: text; -webkit-user-select: text; cursor: text; }
  .path > span { display: inline-block; max-width: 100%; overflow-wrap: anywhere; }   /* 一段一段地折：先在斜杠处换行，单段太长才从中间断 */
  /* 面板盖住了顶栏：窗口拖动由面板的标题接手（顶栏在面板开着时让出拖动区，见 TopBar） */
  :global(.hpc .sh-title) { -webkit-app-region: drag; }
</style>
