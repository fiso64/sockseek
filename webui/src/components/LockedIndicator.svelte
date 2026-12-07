<script lang="ts">
  import Icon from './Icon.svelte';

  /** Marks an entry that cannot be selected: locked, or `reason` otherwise. */
  let { reason }: { reason?: string } = $props();
</script>

<span class="locked-icon" role="img" aria-label={reason ?? 'Locked'} title={reason ?? 'Locked'}><Icon name={reason ? 'info' : 'lock'} /></span>
