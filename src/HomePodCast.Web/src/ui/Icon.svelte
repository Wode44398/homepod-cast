<script>
  import { IC } from '../lib/icons.js';
  let { name, size = 20, stroke = 1.6, class: cls = '' } = $props();
</script>

<svg class="ic {cls}" viewBox="0 0 24 24" width={size} height={size} fill="none" stroke="currentColor" stroke-width={stroke}
  stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false">{@html IC[name] || ''}</svg>

<style>
  .ic { flex: none; display: block; overflow: visible; }
</style>
