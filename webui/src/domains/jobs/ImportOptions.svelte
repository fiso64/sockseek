<script lang="ts">
  import type { ImportOptions } from './import-options';
  // upgrade: the source has songs that could be got as their albums; an artist's are chosen beside the artist.
  let { value, upgrade = true, onchange }: { value: ImportOptions; upgrade?: boolean; onchange: (value: ImportOptions) => void } = $props();
</script>

<section class="panel subtle config-section">
  <h3 class="card-title">Items</h3>
  <div class="config-grid">
    <label><span>Limit items</span><input class="field" type="number" min="1" step="1" value={value.maxTracks} placeholder="All" oninput={(event) => onchange({ ...value, maxTracks: event.currentTarget.value })} /></label>
    <label><span>Offset</span><input class="field" type="number" min="0" step="1" value={value.offset} oninput={(event) => onchange({ ...value, offset: event.currentTarget.value })} /></label>
  </div>
  <label class="config-check"><input type="checkbox" data-testid="import-reverse" checked={value.reverse} onchange={(event) => onchange({ ...value, reverse: event.currentTarget.checked })} /> Reverse order</label>
  {#if upgrade}<label class="config-check"><input type="checkbox" checked={value.upgradeToAlbum} onchange={(event) => onchange({ ...value, upgradeToAlbum: event.currentTarget.checked })} /> Upgrade song items to albums</label>{/if}
</section>
