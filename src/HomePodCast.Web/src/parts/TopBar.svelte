<script>
  // 顶上不画通栏：左边只有名字（设置页里换成返回钮 + 页名），右边一枚胶囊装着设置 / 最小化 / 关闭，浮在墙上；
  // 空白处是窗口的拖动区。内容滚到底下时由一层渐隐化开，没有硬边。
  import { UI } from '../lib/store.svelte.js';
  import { send, go } from '../lib/host.js';
  import { t } from '../lib/i18n.js';
  import Icon from '../ui/Icon.svelte';
  const inSet = $derived(UI.page === 'settings');
</script>

<div class="topfade" class:on={inSet || UI.scrolled}></div>
<header class="bar" class:set={inSet} class:under={UI.diag}>
  <div class="lead">
    <div class="brand" aria-hidden={inSet}>HomePod Cast</div>
    <div class="back" inert={!inSet}>
      <div class="cap"><button type="button" aria-label={t('nav.back')} title={t('nav.back')} onclick={() => go('main')}><Icon name="back" size={19} stroke={1.9} /></button></div>
      <span class="ttl">{t('set.title')}</span>
    </div>
  </div>
  <div class="cap wc">
    <button type="button" class="gear" inert={inSet} aria-label={t('win.settings')} title={t('win.settings')} onclick={() => go('settings')}><Icon name="gear" size={18} stroke={1.5} /></button>
    <button type="button" aria-label={t('win.min')} title={t('win.min')} onclick={() => send('win', { a: 'minimize' })}><Icon name="minus" size={17} stroke={1.7} /></button>
    <button type="button" class="x" aria-label={t('win.close')} title={t('win.close')} onclick={() => send('win', { a: 'close' })}><Icon name="close" size={17} stroke={1.7} /></button>
  </div>
</header>

<style>
  /* 内容滚上来之后（以及设置页里）压一层实的：胶囊和页名后面不透字。没滚动时不加，让墙一直铺到窗口顶上 */
  .topfade { position: absolute; left: 0; right: 0; top: 0; height: 88px; z-index: 50; pointer-events: none; opacity: 0; transition: opacity 220ms linear;
    background: linear-gradient(rgb(var(--bg-rgb)) 0, rgb(var(--bg-rgb)) 46px, rgba(var(--bg-rgb), .8) 62px, rgba(var(--bg-rgb), 0) 100%); }
  .topfade.on { opacity: 1; }
  .bar { position: absolute; left: 0; right: 0; top: 0; height: 58px; z-index: 60; padding: 12px 12px 0 20px; display: flex; align-items: flex-start; justify-content: space-between; -webkit-app-region: drag; }
  /* 诊断面板升上来盖住顶栏时，这里不再是拖动区（否则面板左上角的关闭钮会被当成标题栏）；拖动改由面板的标题接手 */
  .bar.under, .bar.under .back { -webkit-app-region: no-drag; }
  .lead { position: relative; height: 36px; flex: 1; min-width: 0; }
  .brand, .back { position: absolute; left: 0; top: 0; height: 36px; display: flex; align-items: center; transition: opacity 200ms linear, transform 420ms var(--out); }
  .brand { font-size: 13px; font-weight: 500; color: var(--i-label2); }
  .back { left: -8px; gap: 12px; opacity: 0; transform: translateX(14px); pointer-events: none; -webkit-app-region: no-drag; }
  .ttl { font: 500 18px/24px var(--display); }
  .set .brand { opacity: 0; transform: translateX(-14px); transition: opacity 120ms linear, transform 300ms var(--in); }
  .set .back { opacity: 1; transform: none; pointer-events: auto; transition: opacity 220ms linear 60ms, transform 460ms var(--out) 40ms; }

  .cap { height: 36px; padding: 2px; display: flex; align-items: center; border-radius: 18px; background: color-mix(in srgb, var(--raise) 42%, transparent); -webkit-backdrop-filter: blur(16px) saturate(1.3); backdrop-filter: blur(16px) saturate(1.3);
    box-shadow: inset 0 .5px 0 rgba(255, 255, 255, .16), 0 0 0 .5px var(--i-label4), 0 6px 18px rgba(0, 0, 0, .10); -webkit-app-region: no-drag; }
  .cap button { width: 34px; height: 32px; border: 0; padding: 0; background: none; border-radius: 16px; display: grid; place-items: center; color: var(--i-label2); cursor: pointer; outline: none; transition: background-color 120ms linear, color 120ms linear, width 320ms var(--out), opacity 180ms linear; }
  .back .cap button { width: 32px; }
  .cap button:hover { background: var(--i-fill3); color: var(--i-label); }
  .cap button:active { background: var(--i-fill2); }
  .cap button.x:hover { color: var(--i-red); }
  .cap button:focus-visible { box-shadow: inset 0 0 0 1.5px var(--i-accent); }
  .set .gear { width: 0; opacity: 0; overflow: hidden; pointer-events: none; }
</style>
