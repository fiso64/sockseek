<script lang="ts">
  import Icon from '../Icon.svelte';

  type Props = (
    | { kind?: 'cancel' | 'remove' | 'retry' | 'next'; label: string }
    | { kind: 'retry-folder'; missingFiles: number }
  ) & {
    disabled?: boolean;
    onclick: () => void;
  };

  let props: Props = $props();
  let retry = $derived(props.kind === 'retry' || props.kind === 'retry-folder');
  let danger = $derived(!retry && props.kind !== 'next');
  let label = $derived(props.kind === 'retry-folder'
    ? `Retry ${props.missingFiles} missing ${props.missingFiles === 1 ? 'file' : 'files'}`
    : props.label);
</script>

<button type="button" class:retry class:remove={props.kind === 'remove'} class:danger
  class="button quiet icon-button small transfer-item-action-button" aria-label={label} title={label}
  data-testid={props.kind === 'retry-folder' ? 'retry-directory' : props.kind === 'next' ? 'try-next' : undefined}
  data-text={retry ? 'Retry' : props.kind === 'next' ? 'Try next source' : props.kind === 'remove' ? 'Remove from history' : 'Cancel'}
  disabled={props.disabled} onclick={props.onclick}>
  <!-- Rows show the icon alone; the transfer details dialog shows data-text beside it. -->
  <Icon name={retry ? 'refresh' : props.kind === 'next' ? 'next' : props.kind === 'remove' ? 'trash' : 'x'} />
</button>
