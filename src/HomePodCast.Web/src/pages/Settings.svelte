<script>
  // 设置页：通用 / 连接 / 音频 / 高级 / 关于。改一项当场生效（页面先改、同时告诉宿主），没有「保存」。
  // 开关、分段、滑块、菜单都是 bridge 的液态玻璃原件；它们的透镜要采得到底下的卡片，所以卡片和行上不加 transform / opacity / filter。
  import Toggle from '@web/components/ios27/Toggle.svelte';
  import Segmented from '@web/components/ios27/Segmented.svelte';
  import Slider from '@web/components/ios27/Slider.svelte';
  import MorphMenu from '@web/components/ios27/MorphMenu.svelte';
  import { S } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t } from '../lib/i18n.js';
  import { portal } from '../ui/portal.js';
  import { grow, shrink } from '../ui/grow.js';
  import { segWidth } from '../ui/measure.js';
  import Icon from '../ui/Icon.svelte';
  import Digits from '../ui/Digits.svelte';
  import HotkeyField from '../ui/HotkeyField.svelte';

  const st = $derived(S.settings);
  function set(k, v) {
    if (S.settings[k] === v) return;
    S.settings[k] = v;
    send('set', { k, v });
  }
  const flip = (k) => () => set(k, !S.settings[k]);

  // 分段：各段等宽，整条的宽度按最长那一段的字量出来；一行放不下（英文、窄窗口）时分段自己落到下一行并占满
  const seg = (list) => { const options = list.map(([value, key]) => ({ value, label: t(key) })); return { options, w: segWidth(options) }; };
  const closeSeg = $derived(seg([[false, 'set.closeHide'], [true, 'set.closeExit']]));
  const themeSeg = $derived(seg([[0, 'set.themeSys'], [1, 'set.themeLight'], [2, 'set.themeDark']]));
  const langSeg = $derived(seg([[0, 'set.themeSys'], [1, 'set.langZh'], [2, 'set.langEn']]));
  const ditherSeg = $derived(seg([[0, 'set.ditherShaped'], [1, 'set.ditherTpdf'], [2, 'set.ditherOff']]));
  const resSeg = $derived(seg([[0, 'set.resStd'], [1, 'set.resHigh']]));

  // 重试次数 0–10：拖动时数字跟手，松手（吸到档位）才报给宿主
  let dragN = $state(-1);
  const attempts = $derived(dragN >= 0 ? dragN : st.reconnectAttempts);

  // 本机设备名：失焦或回车时提交；Esc 放弃这次改动
  let name = $state(''), editing = $state(false);
  $effect(() => { const v = st.localName ?? ''; if (!editing) name = v; });
  function commitName() {
    editing = false;
    const v = name.trim();
    if (v === (st.localName ?? '')) { name = v; return; }
    set('localName', v);
  }
  function nameKey(e) {
    if (e.key === 'Enter') e.currentTarget.blur();
    else if (e.key === 'Escape') { name = st.localName ?? ''; e.currentTarget.blur(); }
  }

  // 日志级别：行尾的取值钮，点开是从它身上长出来的液态菜单
  let logBtn = $state(), logOpen = $state(false);
  const logItems = $derived((st.logLevels ?? []).map((lv) => ({ label: lv, checked: lv === st.logLevel, onclick: () => set('logLevel', lv) })));
  // 菜单开着时 Esc 先收菜单（抢在外层「Esc 返回主页」之前）
  function esc(e) { if (e.key === 'Escape' && logOpen && !e.defaultPrevented) { logOpen = false; e.preventDefault(); } }
</script>

<svelte:window onkeydowncapture={esc} />

<div class="page">
  <section class="sec">
    <div class="sec-h"><span>{t('set.general')}</span></div>
    <div class="card">
      <div class="row">
        <span class="lbl">{t('set.startup')}</span>
        <Toggle checked={st.runAtStartup} label={t('set.startup')} onchange={flip('runAtStartup')} />
      </div>
      {#if st.startupBlocked}<p class="note warn" in:grow out:shrink>{t('set.startupBlocked')}</p>{/if}
      <div class="row sep">
        <span class="lbl">{t('set.startMin')}</span>
        <Toggle checked={st.startMinimized} label={t('set.startMin')} onchange={flip('startMinimized')} />
      </div>
      <div class="row fit">
        <span class="lbl">{t('set.close')}</span>
        <div class="ctl" style:--w="{closeSeg.w}px"><Segmented size="small" options={closeSeg.options} value={!!st.closeExits} label={t('set.close')} onchange={(v) => set('closeExits', v)} /></div>
      </div>
      <div class="row fit">
        <span class="lbl">{t('set.theme')}</span>
        <div class="ctl" style:--w="{themeSeg.w}px"><Segmented size="small" options={themeSeg.options} value={st.themeIndex} label={t('set.theme')} onchange={(v) => set('themeIndex', v)} /></div>
      </div>
      <div class="row fit">
        <span class="lbl">{t('set.lang')}</span>
        <div class="ctl" style:--w="{langSeg.w}px"><Segmented size="small" options={langSeg.options} value={st.languageIndex} label={t('set.lang')} onchange={(v) => set('languageIndex', v)} /></div>
      </div>
      <div class="row">
        <span class="lbl">{t('set.notify')}</span>
        <Toggle checked={st.notifications} label={t('set.notify')} onchange={flip('notifications')} />
      </div>
      <div class="row">
        <span class="lbl">{t('set.hotkey')}</span>
        <HotkeyField value={st.hotkey} label={t('set.hotkey')} onchange={(v) => set('hotkey', v)} />
      </div>
      {#if st.hotkeyError}<p class="note err" in:grow out:shrink>{st.hotkeyError}</p>{/if}
    </div>
  </section>

  <section class="sec">
    <div class="sec-h"><span>{t('set.conn')}</span></div>
    <div class="card">
      <div class="row">
        <span class="lbl">{t('set.autoRe')}</span>
        <Toggle checked={st.autoReconnect} label={t('set.autoRe')} onchange={flip('autoReconnect')} />
      </div>
      <div class="row att" class:off={!st.autoReconnect}>
        <span class="lbl">{t('set.attempts')}</span>
        <div class="sl">
          <Slider value={st.reconnectAttempts / 10} steps={11} disabled={!st.autoReconnect} label={t('set.attempts')}
            oninput={(f) => (dragN = Math.round(f * 10))} onchange={(f) => set('reconnectAttempts', Math.round(f * 10))} onend={() => (dragN = -1)} />
        </div>
        <span class="val n"><Digits text={String(attempts)} /></span>
      </div>
      <div class="row">
        <span class="lbl">{t('set.autoLast')}</span>
        <Toggle checked={st.autoConnectLast} label={t('set.autoLast')} onchange={flip('autoConnectLast')} />
      </div>
    </div>
  </section>

  <section class="sec">
    <div class="sec-h"><span>{t('set.audio')}</span></div>
    <div class="card">
      <div class="row fit">
        <span class="lbl">{t('set.dither')}</span>
        <div class="ctl" style:--w="{ditherSeg.w}px"><Segmented size="small" options={ditherSeg.options} value={st.ditherIndex} label={t('set.dither')} onchange={(v) => set('ditherIndex', v)} /></div>
      </div>
      <div class="row fit">
        <span class="lbl">{t('set.resample')}</span>
        <div class="ctl" style:--w="{resSeg.w}px"><Segmented size="small" options={resSeg.options} value={st.resampleIndex} label={t('set.resample')} onchange={(v) => set('resampleIndex', v)} /></div>
      </div>
    </div>
  </section>

  <section class="sec">
    <div class="sec-h"><span>{t('set.adv')}</span></div>
    <div class="card">
      <div class="row">
        <span class="lbl">{t('set.localName')}</span>
        <input class="inp" type="text" value={name} placeholder={S.app.machine} maxlength="63" spellcheck="false" autocomplete="off" aria-label={t('set.localName')}
          oninput={(e) => (name = e.currentTarget.value)} onfocus={() => (editing = true)} onblur={commitName} onkeydown={nameKey} />
      </div>
      <div class="row pk">
        <span class="lbl">{t('set.log')}</span>
        <button type="button" class="pick" bind:this={logBtn} disabled={!logItems.length} aria-haspopup="menu" aria-expanded={logOpen} onclick={() => (logOpen = !logOpen)}>
          <span>{st.logLevel}</span><Icon name="updown" size={16} stroke={1.7} />
        </button>
      </div>
      <div class="row">
        <span class="lbl">{t('set.soft')}</span>
        <Toggle checked={st.softwareRendering} label={t('set.soft')} onchange={flip('softwareRendering')} />
      </div>
    </div>
  </section>

  <section class="sec">
    <div class="sec-h"><span>{t('set.about')}</span></div>
    <div class="card">
      <div class="row">
        <span class="lbl">{t('set.version')}</span>
        <span class="val num ver">{S.app.version}</span>
      </div>
    </div>
    <p class="foot">{t('set.aboutText')}</p>
  </section>
</div>

<div class="port" use:portal>
  <MorphMenu open={logOpen} anchor={logBtn} items={logItems} width={200} onclose={() => (logOpen = false)} />
</div>

<style>
  /* 带分段的行：标签不压缩，分段按量出来的宽度贴行尾；两样加起来超过行宽时分段换到下一行、占满整行
     （标签的 flex-grow 远大于分段：同在一行时余量全归标签，分段保持原宽；分段独占一行时余量全归它）。 */
  .row.fit { flex-wrap: wrap; row-gap: 9px; padding-top: 9px; padding-bottom: 9px; }
  .row.fit > .lbl { flex: 9999 0 auto; }
  .ctl { flex: 1 0 var(--w); min-width: 0; max-width: 100%; }

  /* 重试次数：标签、滑块、数字一行；自动重连关着时整行退成次要色（滑块自己会变淡，不在行上加透明度） */
  .row.att { padding-top: 3px; padding-bottom: 3px; gap: 14px; }
  .row.att > .lbl { flex: none; transition: color 200ms linear; }
  .sl { flex: 1; min-width: 96px; }
  .row.att > .n { width: 22px; text-align: right; color: var(--i-label); font-weight: 600; transition: color 200ms linear; }
  .att.off > .lbl, .att.off > .n { color: var(--i-label3); }

  /* 行内文本框：bridge 设置页行内输入的样子（高 34、圆角 10、三级填充） */
  .inp { flex: 0 1 186px; min-width: 96px; height: 34px; padding: 0 11px; border: 0; border-radius: 10px; background: var(--i-fill3); font-size: 16px; outline: none; text-overflow: ellipsis;
    user-select: text; -webkit-user-select: text; cursor: text; caret-color: var(--i-accent); box-shadow: inset 0 0 0 1.5px transparent; transition: box-shadow 160ms linear, background-color 160ms linear; }
  .inp::placeholder { color: var(--i-label3); opacity: 1; }
  .inp:hover { background: var(--i-fill2); }
  .inp:focus { background: var(--i-field); box-shadow: inset 0 0 0 1.5px var(--i-accent); }

  /* 取值钮（点开菜单） */
  .row.pk { padding-right: 8px; }
  .pick { flex: none; display: inline-flex; align-items: center; gap: 5px; height: 36px; padding: 0 8px 0 12px; border: 0; background: none; border-radius: 12px;
    color: var(--i-label2); cursor: pointer; outline: none; transition: background-color 120ms linear, color 120ms linear; }
  .pick:hover:not(:disabled) { background: var(--i-press); color: var(--i-label); }
  .pick:focus-visible { box-shadow: 0 0 0 2px color-mix(in srgb, var(--i-accent) 35%, transparent); }
  .pick:disabled { cursor: default; color: var(--i-label3); }

  .ver { user-select: text; -webkit-user-select: text; cursor: text; }
  .foot { margin: 8px 16px 0; font-size: 13px; line-height: 18px; color: var(--i-label2); user-select: text; -webkit-user-select: text; cursor: text; }
  .port { display: contents; }
</style>
