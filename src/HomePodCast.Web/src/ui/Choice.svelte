<script>
  // 分段选择：一道浅槽，里面一块浮起的面滑到选中的那一格。每格可以带第二行小字（延迟档的毫秒数）。
  // 按住浮块能拖，松手吸到最近一格；方向键换格。点别处直接滑过去。
  import { untrack } from 'svelte';
  let { options = [], value, onchange, label = '', tall = false } = $props();
  const n = $derived(Math.max(1, options.length)), idx = $derived(options.findIndex((o) => o.value === value));
  let el = $state(), pos = $state(untrack(() => Math.max(0, idx))), drag = $state(null);
  $effect(() => { const i = idx; if (!untrack(() => drag) && i >= 0) pos = i; });
  const cell = () => (el.clientWidth - 6) / n;
  function pick(i) { i = Math.max(0, Math.min(n - 1, i)); pos = i; if (options[i].value !== value) onchange?.(options[i].value); }
  function down(e) {
    if (e.button !== 0) return;
    const i = (e.clientX - el.getBoundingClientRect().left - 3) / cell();
    if (Math.floor(i) !== idx) return;
    el.setPointerCapture(e.pointerId); drag = { x: e.clientX, from: idx, moved: false };
  }
  function move(e) {
    if (!drag) return;
    const d = e.clientX - drag.x;
    if (!drag.moved && Math.abs(d) < 4) return;
    drag.moved = true; pos = Math.max(0, Math.min(n - 1, drag.from + d / cell()));
  }
  function up(e) { if (!drag) return; const g = drag; drag = null; if (g.moved && e.type === 'pointerup') pick(Math.round(pos)); else pos = Math.max(0, idx); }
  function key(e) {
    const d = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[e.key];
    if (!d) return;
    e.preventDefault();
    const i = Math.max(0, Math.min(n - 1, idx + d)); pick(i); el.children[i + 1]?.focus();
  }
</script>

<!-- svelte-ignore a11y_interactive_supports_focus -->
<div class="ch" class:tall class:drag={drag?.moved} role="radiogroup" aria-label={label} bind:this={el} style:--n={n} style:--p={pos}
  onpointerdown={down} onpointermove={move} onpointerup={up} onpointercancel={up} onkeydown={key}>
  <i class="pill" class:none={idx < 0}></i>
  {#each options as o, i (o.value)}
    <button type="button" class="op" class:on={i === idx} role="radio" aria-checked={i === idx} tabindex={i === Math.max(0, idx) ? 0 : -1} onclick={() => pick(i)}>
      <span class="a">{o.label}</span>{#if o.sub != null}<span class="b num">{o.sub}</span>{/if}
    </button>
  {/each}
</div>

<style>
  .ch { position: relative; display: grid; grid-template-columns: repeat(var(--n), minmax(0, 1fr)); height: 40px; padding: 3px; border-radius: 14px; background: var(--well); box-shadow: var(--well-edge); touch-action: pan-y; }
  .ch.tall { height: 52px; border-radius: 17px; }
  .pill { position: absolute; left: 3px; top: 3px; bottom: 3px; width: calc((100% - 6px) / var(--n)); border-radius: 11px; background: var(--chip); box-shadow: var(--chip-edge); transform: translateX(calc(var(--p) * 100%)); transition: transform 460ms var(--spring); }
  .tall .pill { border-radius: 14px; }
  .drag .pill { transition: none; }
  .pill.none { opacity: 0; }
  .op { position: relative; min-width: 0; border: 0; background: none; padding: 0 4px; border-radius: 11px; display: flex; flex-direction: column; align-items: center; justify-content: center; cursor: pointer; outline: none; color: var(--i-label2); transition: color 160ms linear; }
  .op:hover, .op.on { color: var(--i-label); }
  .op:focus-visible { box-shadow: inset 0 0 0 1.5px var(--i-accent); }
  .a { max-width: 100%; font-size: 13.5px; line-height: 18px; font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .b { font-size: 11px; line-height: 14px; opacity: .62; }
</style>
