<script lang="ts">
  import Icon from '../../components/Icon.svelte';
  import { onMount, untrack } from 'svelte';
  import Modal from '../../components/Modal.svelte';
  import SettingsRows from '../../components/SettingsRows.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import SearchConfigPanel from '../../components/SearchConfigPanel.svelte';
  import DownloadOptionsPanel from '../../components/DownloadOptionsPanel.svelte';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';
  import { mergeSettingsPatch } from '../jobs/download-options';
  import { clearSection, editedSettings, nextSettingsSessions, resetSection, resolveSettings, restoreSection, settingsRows, withoutSettings, type SettingsEdits, type SettingsSection } from '../jobs/settings-edits';

  type Wishlist = Schema<'WishlistDto'>;
  let { wishlist, deleting = false, onclose, onsaved, ondeleted }: {
    /** The wishlist to change; none creates one. */
    wishlist: Wishlist | null;
    /** Opens asking whether to delete it. */
    deleting?: boolean;
    onclose: () => void;
    onsaved: (wishlist: Wishlist) => void;
    ondeleted: (wishlistId: string) => void;
  } = $props();

  // svelte-ignore state_referenced_locally
  const saved = wishlist?.settings;
  let name = $state(saved?.name ?? '');
  let onFound = $state(saved?.onFound ?? 'Download');
  let automatic = $state(saved?.automatic ?? true);
  let searchOnAdd = $state(saved?.searchOnAdd ?? true);
  let exportPath = $state(saved?.exportPath ?? '');
  // Off, it exports nowhere; the path stays in its field while the dialog is open.
  let exporting = $state(Boolean(saved?.exportPath));
  const capabilities = { albumFolderEnrichment: true, playlistOutput: true, nameFormat: true, recordCheck: true };
  // What every item starts from: one row a section, as the
  // automatic download dialog has them. Download options mean nothing while a wishlist only searches.
  let edits = $state<SettingsEdits>({ family: 'mixed', capabilities });
  let own = $state.raw(saved?.downloadSettings ?? undefined);
  let section = $state<SettingsSection | null>(null);
  let sections = $derived(settingsRows(edits, onFound === 'Download' ? ['filtering', 'ranking', 'download'] : ['filtering', 'ranking']));
  let settingsError = $state<Error | null>(null);
  let error = $state<Error | null>(null);
  let busy = $state(false);
  let confirmingDelete = $state(untrack(() => deleting));

  onMount(() => {
    const abort = new AbortController();
    void (async () => {
      try {
        const { conditions, download } = nextSettingsSessions(null, await resolveSettings({ job: { kind: 'Extract', input: '', inputType: 'String' },
          options: { profileNames: [...(saved?.profileNames ?? [])] } }, own, own, abort.signal));
        edits = { ...edits, conditions, download };
      } catch (cause) {
        if (!abort.signal.aborted) settingsError = cause instanceof Error ? cause : new Error(String(cause));
      }
    })();
    return () => abort.abort();
  });

  function reset(which: SettingsSection): void { own = withoutSettings(own, resetSection(edits, which)); }
  function undo(which: SettingsSection): void {
    reset(which);
    own = mergeSettingsPatch(own, restoreSection(edits, which));
  }

  async function act(action: () => Promise<void>): Promise<void> {
    busy = true;
    error = null;
    try { await action(); }
    catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
    finally { busy = false; }
  }

  const save = () => act(async () => {
    const downloadSettings = editedSettings(own, edits);
    const settings: Schema<'WishlistSettingsDto'> = { name: name.trim(), onFound, automatic, searchOnAdd, exportPath: exporting && exportPath.trim() || null, profileNames: saved?.profileNames,
      downloadSettings: Object.keys(downloadSettings).length ? downloadSettings : null };
    onsaved(wishlist ? await daemonApi.updateWishlist(wishlist.wishlistId, settings) : await daemonApi.createWishlist(settings));
  });

  // The dialog is headed by the wishlist's name, which is renamed in place. A new wishlist has a name field instead.
  let renaming = $state(false);
  let nameBefore = '';
  function rename(): void {
    nameBefore = name;
    renaming = true;
  }
  function nameKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && !event.ctrlKey && !event.isComposing) { event.preventDefault(); if (name.trim()) finishRename(); }
    else if (event.key === 'Escape') {
      // Escape gives the name back, not the dialog up.
      event.preventDefault();
      event.stopPropagation();
      name = nameBefore;
      finishRename();
    }
  }
  // The keyboard returns to the pencil it renamed from.
  let renamedByKey = false;
  function finishRename(): void {
    renamedByKey = true;
    renaming = false;
  }
  const focusOnMount = (input: HTMLInputElement) => { input.focus(); input.select(); };
  // Just turned on, its path is asked for at once.
  const focusEmpty = (input: HTMLInputElement) => { if (!input.value) input.focus(); };
  const focusAfterRename = (button: HTMLButtonElement) => { if (renamedByKey) button.focus(); renamedByKey = false; };

  const remove = () => act(async () => {
    await daemonApi.deleteWishlist(wishlist!.wishlistId);
    ondeleted(wishlist!.wishlistId);
  });
</script>

<Modal title={saved ? name.trim() || saved.name : 'New wishlist'} heading={saved ? title : undefined} top flush focusField={!saved} locked={busy} error={error?.message} {onclose}>
  <div class="wishlist-settings" class:new={!saved} data-testid="wishlist-settings">
    {#if !saved}
      <label class="wishlist-settings-name"><span>Name</span><input class="field" type="text" data-testid="wishlist-name" bind:value={name} use:focusOnMount /></label>
    {/if}
    <div class="wishlist-settings-panel">
      <!-- One row per setting, as the System settings list them: what it does on the left, its control on the right. -->
      <ul class="panel inset setting-rows">
        <li>
          <div>
            <div class="setting-title"><strong>Mode</strong></div>
            <p>{onFound === 'SearchOnly' ? 'Keeps the results on each item for you to choose from. Songs and albums only.' : 'Downloads the best match automatically.'}</p>
          </div>
          <div class="segmented-control" role="group" aria-label="Mode">
            <button type="button" data-testid="wishlist-on-found-download" class:active={onFound === 'Download'} aria-pressed={onFound === 'Download'} onclick={() => (onFound = 'Download')}>Download</button>
            <button type="button" data-testid="wishlist-on-found-search-only" class:active={onFound === 'SearchOnly'} aria-pressed={onFound === 'SearchOnly'} onclick={() => { onFound = 'SearchOnly'; if (section === 'download') section = null; }}>Search only</button>
          </div>
        </li>
        {@render toggle('wishlist-automatic', 'Run automatically', 'Searches for one item each time the Soulseek server allows a wishlist search. When off, the wishlist runs only when you press Run now.',
          automatic, () => (automatic = !automatic))}
        {@render toggle('wishlist-search-on-add', 'Search on add', 'Runs a search as soon as an item is added or edited. When off, the item waits for the next run.',
          searchOnAdd, () => (searchOnAdd = !searchOnAdd))}
        {@render toggle('wishlist-export', 'Export to file', 'Keeps a list file up to date with the items still wanted. Notes are included as comments.',
          exporting, () => (exporting = !exporting))}
        {#if exporting}
          <li class="wishlist-export">
            <input data-testid="wishlist-export-path" class="field" type="text" aria-label="Export file path" autocomplete="off" spellcheck="false" placeholder="Full path on the daemon's machine" bind:value={exportPath} use:focusEmpty />
            {#if wishlist?.exportError && exportPath.trim() === saved?.exportPath}<p class="wishlist-export-error" role="alert">{wishlist.exportError}</p>{/if}
          </li>
        {/if}
      </ul>
      <h3 class="wishlist-settings-heading">Settings</h3>
      {#if settingsError}<p role="alert">{settingsError.message}</p>
      {:else if !edits.conditions || !edits.download}<LoadingIndicator label="Loading effective settings" />
      {:else}
        <SettingsRows id="wishlist-settings" testId="wishlist-settings" {sections} bind:open={section} disabled={busy}
          onreset={reset} onundo={undo} onclear={(which) => clearSection(edits, which)}>
          {#snippet panel(shown)}
            {#if shown === 'download'}
              <DownloadOptionsPanel bind:value={edits.download!.values} {capabilities} />
            {:else}
              <SearchConfigPanel showActions={false} mode="track" configurationFamily="mixed" bind:conditions={edits.conditions!.values}
                loadDefaults={() => edits.conditions!.defaults} section={shown === 'filtering' ? 'conditions' : 'ranking'} embedded automatic singleItem={false} />
            {/if}
          {/snippet}
        </SettingsRows>
      {/if}
    </div>
  </div>
  {#snippet actions()}
    {#if wishlist && confirmingDelete}
      <span class="wishlist-settings-confirm">Delete this wishlist and its items?</span>
      <button type="button" class="button" disabled={busy} onclick={() => (confirmingDelete = false)}>Cancel</button>
      <button type="button" class="button primary danger" data-testid="wishlist-delete-confirm" disabled={busy} onclick={() => void remove()}>Delete wishlist</button>
    {:else}
      {#if wishlist}<button type="button" class="button quiet danger wishlist-settings-delete" data-testid="wishlist-delete" disabled={busy} onclick={() => (confirmingDelete = true)}>Delete wishlist</button>{/if}
      <button type="button" class="button primary" data-testid="wishlist-save" aria-keyshortcuts="Control+Enter" disabled={busy || !name.trim()} onclick={() => void save()}>{wishlist ? 'Save' : 'Create wishlist'}</button>
    {/if}
  {/snippet}
</Modal>

<!-- The switch is the keyboard control; the row is a larger target for the pointer. -->
{#snippet toggle(testId: string, title: string, detail: string, on: boolean, flip: () => void)}
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
  <li class="toggles" onclick={(event) => { if (!(event.target as Element).closest('button')) flip(); }}>
    <div><div class="setting-title"><strong>{title}</strong></div><p>{detail}</p></div>
    <button type="button" class="choice setting-switch" role="switch" data-testid={testId} aria-label={title} aria-checked={on} onclick={flip}>
      <span class="switch large" class:on aria-hidden="true"></span>
    </button>
  </li>
{/snippet}

{#snippet title()}
  <span class="wishlist-settings-title">
    {#if renaming}
      <input class="field" type="text" data-testid="wishlist-name" aria-label="Wishlist name" bind:value={name}
        use:focusOnMount onkeydown={nameKeydown} onblur={() => { if (name.trim()) renaming = false; }} />
    {:else}
      <span>{name}</span>
      <button type="button" class="button quiet" data-testid="wishlist-rename" aria-label="Rename wishlist" title="Rename" disabled={busy} onclick={rename} use:focusAfterRename><Icon name="pencil" /></button>
    {/if}
  </span>
{/snippet}
