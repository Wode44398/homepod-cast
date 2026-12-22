<script>
  // 会跳动的数字：一格一个字符，按「从右数第几位」对号。刷新时只有变了的那几格换——旧字往上退、新字从下面补上，
  // 没变的纹丝不动；等宽 / 表格数字下每格宽度只跟字符有关，数值在变，整串不会左右抖。
  let { text = '' } = $props();
  const chars = $derived([...String(text ?? '')]);
  const calm = () => document.hidden || matchMedia('(prefers-reduced-motion: reduce)').matches;

  function roll(node, ch) {
    let cur = ch;
    return {
      update(next) {
        if (next === cur) return;
        const old = cur;
        cur = next;
        if (calm() || !node.isConnected) return;
        const ghost = document.createElement('span');
        ghost.className = 'dg-g';
        ghost.textContent = old;
        ghost.setAttribute('aria-hidden', 'true');
        node.parentNode.appendChild(ghost);
        // 退场短、加速走；进场长一些、减速落位
        ghost.animate([{ transform: 'translateY(0)', opacity: 1 }, { transform: 'translateY(-44%)', opacity: 0 }],
          { duration: 150, easing: 'cubic-bezier(.5, 0, .75, .2)', fill: 'forwards' }).onfinish = () => ghost.remove();
        node.animate([{ transform: 'translateY(48%)', opacity: 0 }, { transform: 'translateY(0)', opacity: 1 }],
          { duration: 300, easing: 'cubic-bezier(.2, .9, .25, 1)' });
      },
    };
  }
</script>

<span class="dg">{#each chars as c, i (chars.length - i)}<span class="dg-c"><span class="dg-v" use:roll={c}>{c}</span></span>{/each}</span>

<style>
  .dg { white-space: pre; font-variant-numeric: tabular-nums; }
  .dg-c { position: relative; display: inline-block; }
  .dg-v { display: inline-block; }
  .dg-c :global(.dg-g) { position: absolute; left: 0; top: 0; pointer-events: none; user-select: none; -webkit-user-select: none; }
</style>
