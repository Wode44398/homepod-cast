<script>
  // 音量：HomePod 自己的音量。一整条就是滑杆：按住哪都能拖，点一下走到那里；滚轮、方向键 ±2。
  // 填充是槽里浮起的一块面（和分段的浮块同一种材质），右缘一道亮线是把手。
  import { S } from '../lib/store.svelte.js';
  import { send } from '../lib/host.js';
  import { t } from '../lib/i18n.js';
  import Icon from '../ui/Icon.svelte';

  // 拖动时显示手上的值，宿主回推的（慢半拍的）值不让它拽回去；松手后等宿主追上（最多 600 ms）再交还
  let el = $state(), drag = $state(false), hold = $state(false), local = $state(0), sent = -1, timer = 0;
  const v = $derived(hold ? local : S.volume.value), muted = $derived(S.volume.muted);
  const icon = $derived(muted || v === 0 ? 'speakerOff' : v < 45 ? 'speakerLow' : 'speaker');
  const db = $derived(muted || S.volume.db <= -100 ? '−∞' : S.volume.db.toFixed(1).replace('-', '−'));
  $effect(() => { if (hold && !drag && S.volume.value === local) hold = false; });
  function set(n) { local = Math.max(0, Math.min(100, Math.round(n))); hold = true; if (local !== sent) { sent = local; send('setVolume', { v: local }); } }
  function done() { drag = false; clearTimeout(timer); timer = setTimeout(() => (hold = false), 600); }
  const at = (e) => { const r = el.getBoundingClientRect(); return (e.clientX - r.left - 48) / (r.width - 51) * 100; };
  function down(e) {
    if (e.button !== 0 || e.target.closest('.mute')) return;
    el.setPointerCapture(e.pointerId); clearTimeout(timer); drag = true; sent = -1; set(at(e));
  }
  const move = (e) => { if (drag) set(at(e)); };
  function step(d) { clearTimeout(timer); sent = -1; set(v + d); done(); }
  function key(e) {
    const d = { ArrowRight: 2, ArrowUp: 2, ArrowLeft: -2, ArrowDown: -2, PageUp: 10, PageDown: -10, Home: -100, End: 100 }[e.key];
    if (d) { step(d); e.preventDefault(); }
  }
  let acc = 0;
  // 窗口矮到整页要滚动时，滚轮归页面：滚页面路过这里不能把音量改了
  const pageScrolls = () => { const p = el.closest('.page'); return !!p && p.scrollHeight > p.clientHeight + 1; };
  function wheel(e) { if (pageScrolls()) return; e.preventDefault(); acc += e.deltaY; while (Math.abs(acc) >= 50) { const s = Math.sign(acc); acc -= s * 50; step(-s); } }
  const nowheel = (node) => { node.addEventListener('wheel', wheel, { passive: false }); return { destroy() { node.removeEventListener('wheel', wheel); } }; };
</script>

<div class="vol" class:muted class:drag style:--v={v / 100}>
  <div class="bar" bind:this={el} use:nowheel role="slider" tabindex="0" aria-label={t('vol.title')} aria-valuemin="0" aria-valuemax="100" aria-valuenow={v} aria-valuetext="{v}, {db} dB"
    onpointerdown={down} onpointermove={move} onpointerup={done} onpointercancel={done} onkeydown={key}>
    <i class="lit"></i><i class="grip"></i>
    <div class="face" aria-hidden="true"><Icon name={icon} size={21} /><span class="rd num"><small>{db} dB</small><b>{v}</b></span></div>
  </div>
  <button type="button" class="mute" aria-label={t(muted ? 'vol.unmute' : 'vol.mute')} title={t(muted ? 'vol.unmute' : 'vol.mute')} aria-pressed={muted} onclick={() => send('toggleMute')}></button>
</div>

<style>
  .vol { position: relative; margin: 0 16px; height: 52px; --x: calc(48px + (100% - 51px) * var(--v)); }
  .bar { position: absolute; inset: 0; border-radius: 17px; overflow: hidden; background: var(--well); box-shadow: var(--well-edge); cursor: pointer; outline: none; touch-action: pan-y; }
  .bar:focus-visible { box-shadow: 0 0 0 2px var(--bg), 0 0 0 3.5px var(--i-accent); }
  .lit { position: absolute; left: 3px; top: 3px; bottom: 3px; width: calc(var(--x) - 3px); border-radius: 14px 7px 7px 14px; background: var(--chip); box-shadow: var(--chip-edge); transition: width 260ms var(--out); }
  .grip { position: absolute; left: calc(var(--x) - 9px); top: 50%; width: 3px; height: 20px; margin-top: -10px; border-radius: 2px; background: var(--i-accent); transition: left 260ms var(--out), height 220ms var(--out), margin-top 220ms var(--out), background-color 200ms linear; }
  .bar:hover .grip { height: 24px; margin-top: -12px; }
  .drag .lit { transition: none; }
  .drag .grip { height: 30px; margin-top: -15px; transition: height 220ms var(--out), margin-top 220ms var(--out); }
  .face { position: absolute; inset: 0; display: flex; align-items: center; justify-content: space-between; padding: 0 17px 0 16px; pointer-events: none; }
  .rd { display: flex; align-items: baseline; gap: 9px; }
  .rd small { font-size: 12px; }
  .rd b { min-width: 34px; text-align: right; font: 500 21px/26px var(--display); letter-spacing: -.01em; }
  .muted .grip { background: var(--i-label3); }
  .muted .rd b { opacity: .45; }
  .rd small { color: var(--i-label2); }
  .mute { position: absolute; left: 5px; top: 5px; width: 42px; height: 42px; border: 0; padding: 0; border-radius: 13px; background: none; cursor: pointer; outline: none; transition: background-color 140ms linear; }
  .mute:hover { background: rgba(127, 127, 132, .2); }
  .mute:active { background: rgba(127, 127, 132, .32); }
  .mute:focus-visible { box-shadow: 0 0 0 2px var(--bg), 0 0 0 3.5px var(--i-accent); }
</style>
