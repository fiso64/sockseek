<script lang="ts" generics="T extends string">
  import type { Snippet } from 'svelte';
  import Icon from './Icon.svelte';

  /**
   * Sections of settings as rows that open in place, one at a time. A row shows a dot while its
   * section is changed, and offers to reset or clear it without being opened.
   */
  let { id, testId, sections, open = $bindable(null), disabled = false, onreset, onclear, panel }: {
    /** Names the rows (`<id>-<section>`) and the open panel (`<id>-panel`). */
    id: string;
    /** Names the buttons: `<testId>-<section>-reset` and `-clear`. */
    testId: string;
    sections: readonly { id: T; label: string; customized?: boolean;
      /** The section holds something that can be emptied. */
      clearable?: boolean;
      /** Its contents are drawn without their cards. */
      plain?: boolean }[];
    open?: T | null;
    disabled?: boolean;
    onreset: (section: T) => void;
    onclear?: (section: T) => void;
    panel: Snippet<[T]>;
  } = $props();
</script>

<div class="settings-rows">
  {#each sections as section (section.id)}
    {@const shown = open === section.id}
    <div class="settings-row">
      <div class="settings-row-head">
        <button type="button" id={`${id}-${section.id}`} class="settings-row-toggle" aria-expanded={shown} aria-controls={`${id}-panel`}
          onclick={() => (open = shown ? null : section.id)}>
          <strong>{section.label}</strong>
          {#if section.customized}<i class="settings-disclosure-customized" aria-hidden="true"></i>{/if}
          <Icon name={shown ? 'chevron-down' : 'chevron-right'} />
        </button>
        <!-- Shown only while they would do something, open or not. -->
        <div class="settings-row-actions quiet-buttons">
          {#if section.clearable && onclear}<button class="button" type="button" data-testid={`${testId}-${section.id}-clear`} {disabled} onclick={() => onclear(section.id)}>Clear</button>{/if}
          {#if section.customized}<button class="button" type="button" data-testid={`${testId}-${section.id}-reset`} {disabled} onclick={() => onreset(section.id)}>Reset</button>{/if}
        </div>
      </div>
      {#if shown}
        <div id={`${id}-panel`} class="settings-row-panel" class:plain={section.plain} role="region" aria-labelledby={`${id}-${section.id}`}>
          {@render panel(section.id)}
        </div>
      {/if}
    </div>
  {/each}
</div>

<style>
  .settings-rows { border: 1px solid var(--border); border-radius: var(--radius-md); background: var(--panel-subtle-background); overflow: hidden; }
  .settings-row + .settings-row { border-top: 1px solid var(--border); }
  .settings-row-head { position: relative; }
  .settings-row-actions { position: absolute; inset-block: 0; right: 36px; display: flex; align-items: center; gap: 4px; }
  .settings-row-actions > .button { min-height: 28px; padding: 2px 8px; border-radius: var(--radius-md); font-size: var(--font-sm); }
  .settings-row-toggle {
    width: 100%; min-height: 42px; display: flex; align-items: center; gap: 8px; padding: 0 12px;
    border: 0; border-radius: 0; background: transparent; color: var(--text); font-size: var(--font-sm); font-weight: 600; text-align: left; cursor: pointer;
  }
  .settings-row-toggle:hover { background: var(--surface-subtle); }
  .settings-row-toggle :global(.app-icon) { --app-icon-size: 14px; margin-left: auto; color: var(--muted); }
  .settings-row-panel { min-width: 0; padding: 0 12px 12px; container: search-config / inline-size; }
  .settings-row-panel :global(.search-config-flow) { padding-top: 0; }
  .settings-row-panel :global(.config-section) { padding: 12px; }
  /* Only the conditions keep their cards: the other sections are a few fields in the row itself. */
  .settings-row-panel.plain :global(.config-section) { padding: 0; border: 0; border-radius: 0; background: none; box-shadow: none; }
</style>
