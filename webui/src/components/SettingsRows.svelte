<script lang="ts" generics="T extends string">
  import type { Snippet } from 'svelte';
  import Icon from './Icon.svelte';
  import MenuButton from './MenuButton.svelte';

  /**
   * Sections of settings as rows that open in place, one at a time. A row names what its
   * section changes, shows a dot once it was edited here, and offers to reset or clear it without being opened.
   */
  let { id, testId, sections, open = $bindable(null), disabled = false, onreset, onundo, onclear, panel }: {
    /** Names the rows (`<id>-<section>`) and the open panel (`<id>-panel`). */
    id: string;
    /** Names the buttons: `<testId>-<section>-reset` and `-clear`, and `-undo` and `-defaults` in the menu of the first. */
    testId: string;
    sections: readonly { id: T; label: string; edited?: boolean;
      /** What the section holds of its own, each in a few words. */
      changes?: readonly string[];
      /** The section holds something of its own that can be taken back. */
      resettable?: boolean;
      /** The section was edited here and held something else than its defaults before. Reset then asks which of the two to go back to. */
      undoable?: boolean;
      /** The section holds something that can be emptied. */
      clearable?: boolean }[];
    open?: T | null;
    disabled?: boolean;
    onreset: (section: T) => void;
    onundo: (section: T) => void;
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
          <span class="settings-row-label">
            <strong>{section.label}</strong>
            {#if section.edited}<i class="settings-disclosure-customized" aria-hidden="true"></i>{/if}
            {#if section.changes?.length}
              <span class="settings-row-changes" data-testid={`${testId}-${section.id}-changes`}>
                {#each section.changes as change}<span class="badge" title={change}>{change}</span>{/each}
              </span>
            {/if}
          </span>
          <Icon name={shown ? 'chevron-down' : 'chevron-right'} />
        </button>
        <!-- Shown only while they would do something, open or not. -->
        <div class="settings-row-actions quiet-buttons">
          {#if section.clearable && onclear}<button class="button small" type="button" data-testid={`${testId}-${section.id}-clear`} {disabled} onclick={() => onclear(section.id)}>Clear</button>{/if}
          {#if section.undoable}
            <MenuButton label={`Reset ${section.label.toLowerCase()}`} text="Reset" class="button small" testId={`${testId}-${section.id}-reset`} {disabled}>
              {#snippet children(close)}
                <button type="button" role="menuitem" class="menu-item" data-testid={`${testId}-${section.id}-undo`} onclick={() => { close(); onundo(section.id); }}>Undo changes</button>
                <button type="button" role="menuitem" class="menu-item" data-testid={`${testId}-${section.id}-defaults`} disabled={!section.resettable} onclick={() => { close(); onreset(section.id); }}>Reset to defaults</button>
              {/snippet}
            </MenuButton>
          {:else if section.resettable}<button class="button small" type="button" data-testid={`${testId}-${section.id}-reset`} {disabled} onclick={() => onreset(section.id)}>Reset</button>{/if}
        </div>
      </div>
      {#if shown}
        <div id={`${id}-panel`} class="settings-row-panel" role="region" aria-labelledby={`${id}-${section.id}`}>
          {@render panel(section.id)}
        </div>
      {/if}
    </div>
  {/each}
</div>

<style>
  .settings-rows { border: 1px solid var(--border); border-radius: var(--radius-md); background: var(--panel-subtle-background); overflow: hidden; }
  .settings-row + .settings-row { border-top: 1px solid var(--border); }
  /* The toggle is the whole row; the actions lie on it, in a column its text keeps clear of. */
  .settings-row-head { display: grid; grid-template-columns: minmax(0, 1fr) auto 36px; }
  .settings-row-head > * { grid-row: 1; }
  .settings-row-actions { grid-column: 2; display: flex; align-items: center; gap: 4px; }
  .settings-row-toggle {
    grid-column: 1 / -1; min-height: 42px; display: grid; grid-template-columns: subgrid; align-items: center; padding: 0;
    border: 0; border-radius: 0; background: transparent; color: var(--text); font-size: var(--font-sm); font-weight: 600; text-align: left; cursor: pointer;
  }
  .settings-row-toggle:hover { background: var(--surface-subtle); }
  .settings-row-label { min-width: 0; display: flex; align-items: center; gap: 8px; padding: 8px 12px; }
  .settings-row-changes { min-width: 0; display: flex; flex-wrap: wrap; gap: 4px; }
  .settings-row-changes > .badge { max-width: 100%; overflow: hidden; padding: 1px 6px; border-radius: var(--radius-sm); color: var(--muted); font-size: var(--font-xs); font-weight: 400; text-overflow: ellipsis; white-space: nowrap; }
  .settings-row-toggle :global(.app-icon) { --app-icon-size: 14px; grid-column: 3; justify-self: center; color: var(--muted); }
  @media (max-width: 640px) {
    /* The changes get the row's whole width, below its label and actions. */
    .settings-row-label { grid-area: 1 / 1 / auto / -1; flex-wrap: wrap; padding-block: 11px; }
    .settings-row-changes { flex-basis: 100%; }
    .settings-row-actions { align-self: start; height: 42px; }
    .settings-row-toggle :global(.app-icon) { grid-row: 1; align-self: start; margin-top: 14px; }
  }
  .settings-row-panel { min-width: 0; padding: 0 12px 12px; }
  /* A row's contents are fields in the row itself, without cards of their own. */
  .settings-row-panel :global(.config-section) { padding: 0; border: 0; border-radius: 0; background: none; box-shadow: none; }
</style>
