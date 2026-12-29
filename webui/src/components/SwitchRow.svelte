<script lang="ts">
  /** A setting that is on or off, as a row of a `setting-rows` list. */
  let { title, detail, on, testId, disabled = false, onflip }: {
    title: string;
    /** What it does. */
    detail: string;
    on: boolean;
    testId?: string;
    disabled?: boolean;
    onflip: () => void;
  } = $props();

  // The switch is the keyboard control; the row is a larger target for the pointer.
  function rowClick(event: MouseEvent): void {
    if (!disabled && !(event.target as Element).closest('button')) onflip();
  }
</script>

<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
<li class:toggles={!disabled} onclick={rowClick}>
  <div><div class="setting-title"><strong>{title}</strong></div><p>{detail}</p></div>
  <button type="button" class="choice setting-switch" role="switch" data-testid={testId} aria-label={title} aria-checked={on} {disabled} onclick={onflip}>
    <span class="switch large" class:on aria-hidden="true"></span>
  </button>
</li>
