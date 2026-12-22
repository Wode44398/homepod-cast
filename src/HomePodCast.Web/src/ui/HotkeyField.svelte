<script>
  // 全局快捷键的「按键录制」框。平时把组合键画成一排键帽；点一下进入录制：按住的修饰键当场显示成键帽，
  // 再按下主键就定下来（至少一个修饰键 + 一个主键，和程序注册系统热键的要求一致）；Esc 或焦点离开＝取消。
  // 交出去的是 "Ctrl+Shift+H" 这种串：修饰键 Ctrl / Shift / Alt / Win，主键用 WPF 的 Key 名（程序那边按这个名字解析）。
  import { tick } from 'svelte';
  import { t } from '../lib/i18n.js';

  let { value = '', label = '', onchange } = $props();
  let el = $state(), rec = $state(false), held = $state([]), fresh = $state(false), bad = $state(false);
  const calm = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

  // 键盘上的位置（KeyboardEvent.code）→ WPF Key 名
  const CODE = {
    Space: 'Space', Tab: 'Tab', Enter: 'Enter', Backspace: 'Back', Insert: 'Insert', Delete: 'Delete', Home: 'Home', End: 'End', PageUp: 'PageUp', PageDown: 'PageDown',
    ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right',
    Backquote: 'OemTilde', Minus: 'OemMinus', Equal: 'OemPlus', BracketLeft: 'OemOpenBrackets', BracketRight: 'OemCloseBrackets', Backslash: 'OemPipe',
    Semicolon: 'OemSemicolon', Quote: 'OemQuotes', Comma: 'OemComma', Period: 'OemPeriod', Slash: 'OemQuestion',
    NumpadAdd: 'Add', NumpadSubtract: 'Subtract', NumpadMultiply: 'Multiply', NumpadDivide: 'Divide', NumpadDecimal: 'Decimal',
  };
  function keyName(code) {
    let m;
    if ((m = /^Key([A-Z])$/.exec(code))) return m[1];
    if ((m = /^Digit(\d)$/.exec(code))) return 'D' + m[1];
    if ((m = /^Numpad(\d)$/.exec(code))) return 'NumPad' + m[1];
    if (/^F([1-9]|1\d|2[0-4])$/.test(code)) return code;
    return CODE[code] ?? null;
  }
  // 键帽上写什么
  const FACE = {
    ctrl: 'Ctrl', control: 'Ctrl', shift: 'Shift', alt: 'Alt', win: 'Win', windows: 'Win',
    up: '↑', down: '↓', left: '←', right: '→', pageup: 'PgUp', pagedown: 'PgDn', insert: 'Ins', delete: 'Del', back: 'Backspace', enter: 'Enter', return: 'Enter',
    oemtilde: '`', oemminus: '-', oemplus: '=', oemopenbrackets: '[', oemclosebrackets: ']', oempipe: '\\', oemsemicolon: ';', oemquotes: "'", oemcomma: ',', oemperiod: '.', oemquestion: '/',
    add: 'Num +', subtract: 'Num -', multiply: 'Num *', divide: 'Num /', decimal: 'Num .',
  };
  function face(k) {
    const s = String(k), low = s.toLowerCase();
    let m;
    if ((m = /^d(\d)$/.exec(low))) return m[1];
    if ((m = /^numpad(\d)$/.exec(low))) return 'Num ' + m[1];
    if (FACE[low]) return FACE[low];
    return s.length === 1 ? s.toUpperCase() : s;
  }
  const caps = $derived(String(value || '').split('+').map((s) => s.trim()).filter(Boolean));
  const mods = (e) => [e.ctrlKey && 'Ctrl', e.shiftKey && 'Shift', e.altKey && 'Alt', e.metaKey && 'Win'].filter(Boolean);

  // 内容换了（键帽 ↔ 提示语、多按住一个修饰键）：框的宽度从旧宽度顺着走到新宽度，右缘不动
  async function morph(change) {
    const w0 = el?.offsetWidth ?? 0;
    change();
    await tick();
    const w1 = el?.offsetWidth ?? 0;
    if (!el || calm() || Math.abs(w1 - w0) < 1) return;
    el.animate([{ width: w0 + 'px' }, { width: w1 + 'px' }], { duration: w1 > w0 ? 300 : 220, easing: 'cubic-bezier(.2, .9, .25, 1)' });
  }
  const same = (a, b) => a.length === b.length && a.every((x, i) => x === b[i]);

  function start() { morph(() => { rec = true; held = []; fresh = false; }); }
  function stop() { if (rec) morph(() => { rec = false; held = []; }); }
  function commit(v) {
    morph(() => { rec = false; held = []; fresh = true; });
    setTimeout(() => (fresh = false), 700);
    if (v !== value) onchange?.(v);
  }
  function refuse() {
    if (calm()) return;
    bad = false;
    requestAnimationFrame(() => (bad = true));
  }
  function kd(e) {
    if (!rec) return;
    // 不带修饰键的 Tab 放行：焦点照常走，离开即取消
    if (e.key === 'Tab' && !e.ctrlKey && !e.altKey && !e.metaKey && !e.shiftKey) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.key === 'Escape') { stop(); return; }
    const m = mods(e);
    if (!same(m, held)) morph(() => (held = m));
    if (e.repeat || ['Control', 'Shift', 'Alt', 'AltGraph', 'Meta', 'OS'].includes(e.key)) return;
    const k = keyName(e.code);
    if (!k || !m.length) { refuse(); return; }
    commit([...m, k].join('+'));
  }
  function ku(e) {
    if (!rec) return;
    const m = mods(e);
    if (!same(m, held)) morph(() => (held = m));
  }
</script>

<button type="button" class="hk" class:rec class:bad bind:this={el} data-keys="own" aria-label={label} aria-pressed={rec}
  onclick={() => (rec ? stop() : start())} onkeydown={kd} onkeyup={ku} onblur={stop} onanimationend={() => (bad = false)}>
  {#if rec && !held.length}
    <span class="hint">{t('set.hotkeyRec')}</span>
  {:else if rec}
    {#each held as k (k)}<kbd>{face(k)}</kbd>{/each}<i class="caret" aria-hidden="true"></i>
  {:else if caps.length}
    {#each caps as k, i (i + k)}<kbd class:fresh style:--i={i}>{face(k)}</kbd>{/each}
  {:else}
    <span class="hint">{t('set.hotkeyNone')}</span>
  {/if}
</button>

<style>
  .hk { flex: none; display: inline-flex; align-items: center; justify-content: flex-end; gap: 4px; height: 34px; padding: 0; border: 0; border-radius: 11px;
    background: none; cursor: pointer; outline: none; overflow: hidden; white-space: nowrap; box-shadow: inset 0 0 0 1.5px transparent;
    transition: box-shadow 160ms linear, background-color 160ms linear; }   /* 内距不挂过渡：宽度由 morph() 一个驱动来走 */
  .hk:focus-visible { outline: 2px solid color-mix(in srgb, var(--i-accent) 35%, transparent); outline-offset: 3px; }
  .hk.rec { padding: 0 9px; background: var(--i-field); box-shadow: inset 0 0 0 1.5px var(--i-accent); }
  .hk.rec:focus-visible { outline: none; }
  .hk.bad { animation: hk-no 300ms var(--std); }
  @keyframes hk-no { 20% { transform: translateX(-5px); } 45% { transform: translateX(4px); } 70% { transform: translateX(-2px); } }

  kbd { display: inline-grid; place-items: center; min-width: 26px; height: 24px; padding: 0 7px; border-radius: 7px; background: var(--raise);
    font: 600 12.5px/1 var(--sans); letter-spacing: 0; color: var(--i-label); box-shadow: inset 0 0 0 .5px var(--i-label3), 0 1px 0 var(--i-label4);
    transition: box-shadow 140ms linear; }
  .hk:not(.rec):hover kbd { box-shadow: inset 0 0 0 .5px var(--i-label2), 0 1px 0 var(--i-label4); }
  /* 定下来的那一下：键帽依次弹出来 */
  kbd.fresh { animation: hk-pop 420ms var(--pop) backwards; animation-delay: calc(var(--i) * 50ms); }
  @keyframes hk-pop { from { opacity: 0; transform: scale(.62); } }
  .hint { padding: 0 3px; font-size: 13px; line-height: 18px; color: var(--i-label2); }
  .hk:not(.rec) .hint { padding: 0; }
  /* 录制中、已按住修饰键：一道闪动的竖线，等主键 */
  .caret { width: 1.5px; height: 15px; margin-left: 2px; border-radius: 1px; background: var(--i-accent); animation: hk-blink 1s steps(2, jump-none) infinite; }
  @keyframes hk-blink { to { opacity: .15; } }
</style>
