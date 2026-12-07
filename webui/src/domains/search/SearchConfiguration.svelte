<script lang="ts">
  import { untrack } from 'svelte';
  import { daemonApi } from '../../api/client';
  import SearchConfigPanel from '../../components/SearchConfigPanel.svelte';
  import { searchPanels } from '../../lib/search-panels.svelte';
  import { configuredDefaultSort } from './model';
  import ProfilePicker from '../../components/ProfilePicker.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import type { Schema } from '../../api/types';
  import { draftInMode, searchJobDraft, searchSubmissionOptions, type SearchDraft } from './model';
  import { createEmptySearchConditions, type SearchConditions } from './config-state';
  import { readSearchConditions, editedSearchSettings, requiredFormatsSettings, searchExpectedLength } from './config-mapping';

  let { draft, active, conditions = $bindable(createEmptySearchConditions()), resolved = $bindable(false), customized = $bindable(false), onchange, onvalidation, onclose }: {
    draft: SearchDraft;
    active: boolean;
    conditions?: SearchConditions;
    resolved?: boolean;
    customized?: boolean;
    onchange: (value: SearchDraft) => void;
    onvalidation: (message: string | null, pending: boolean) => void;
    onclose: () => void;
  } = $props();
  let baseline = $state<SearchConditions | null>(null);
  let defaults = $state<SearchConditions | null>(null);
  let initial = $state<SearchDraft | null>(null);
  let appliedProfiles = $state<Schema<'AppliedProfileDto'>[]>([]);
  let profiles = $derived({
    value: draft.profileNames, applied: appliedProfiles,
    onchange: (profileNames: string[]) => onchange({ ...draft, profileNames }),
  });
  let loading = $state(false);
  let displayedMode = $state<SearchDraft['resultMode'] | null>(null);
  let error = $state<string | null>(null);
  let retry = $state(0);
  let loadedKey: string | null = null;
  let validationKey: string | null = null;
  // Split and merged fields share a key; edits to the text or search mode still
  // resolve again because auto-profiles can depend on the search intent.
  let queryKey = $derived(JSON.stringify([draft.resultMode, draft.profileNames, draft.mode === 'split'
    ? (draft.artist && draft.title ? `${draft.artist} - ${draft.title}` : draft.artist || draft.title)
    : draft.query.replace(/ [—–] /, ' - ')]));

  $effect(() => {
    const key = queryKey;
    if (validationKey !== key) {
      validationKey = key;
      onvalidation(null, false);
    }
    // Never apply edits using a different query's condition mapping.
    if (loadedKey !== key) {
      baseline = null;
      initial = null;
      resolved = false;
    }
    if (!active) return;
    retry;
    if (untrack(() => loadedKey === key && baseline !== null)) return;
    const snapshot = untrack(() => JSON.parse(JSON.stringify(draft)) as SearchDraft);
    const controller = new AbortController();
    baseline = null;
    resolved = false;
    initial = null;
    error = null;
    loading = true;
    untrack(() => onvalidation('Search configuration is loading.', true));
    const timer = setTimeout(() => { void (async () => {
      const request = { job: searchJobDraft(snapshot), options: { profileNames: snapshot.profileNames } };
      const [response, defaultResponse] = await Promise.all([
        daemonApi.resolveEffectiveSettings({
          ...request,
          options: searchSubmissionOptions(snapshot),
        }, controller.signal),
        snapshot.searchSettings ? daemonApi.resolveEffectiveSettings(request, controller.signal).catch(() => null) : Promise.resolve(null),
      ]);
      if (controller.signal.aborted) return;
      const search = response.settings.values.search;
      if (!search) throw new Error('The daemon did not return resolved search settings.');
      const defaultSearch = snapshot.searchSettings ? defaultResponse?.settings.values.search : search;
      defaults = defaultSearch ? readSearchConditions(defaultSearch) : null;
      conditions = readSearchConditions(search, snapshot.expectedLength);
      baseline = readSearchConditions(search, snapshot.expectedLength);
      initial = snapshot;
      appliedProfiles = response.appliedProfiles;
      displayedMode = snapshot.resultMode;
      resolved = true;
      loadedKey = key;
    })().catch((cause: unknown) => {
      if (controller.signal.aborted) return;
      error = cause instanceof Error ? cause.message : 'Search configuration unavailable.';
      onvalidation(error, false);
    }).finally(() => { if (!controller.signal.aborted) loading = false; }); }, 0);
    return () => { clearTimeout(timer); controller.abort(); };
  });

  $effect(() => {
    if (draft.profileNames?.length) customized = true;
    else if (baseline && defaults) customized = JSON.stringify(conditions) !== JSON.stringify(defaults);
    // Until the settings resolve for this search, as while the panel is closed, any setting the draft carries counts.
    else customized = Boolean(draft.expectedLength || (draft.searchSettings && Object.keys(draft.searchSettings).length));
  });

  $effect(() => {
    const current = JSON.stringify(conditions);
    const original = baseline;
    const source = initial;
    if (!original || !source) return;
    untrack(() => {
      try {
        const edited = JSON.parse(current) as SearchConditions;
        const searchSettings = editedSearchSettings(source.resultMode, source.searchSettings, original, edited, defaults);
        const expectedLength = searchExpectedLength(edited.track.expectedLength);
        error = null;
        onvalidation(null, false);
        onchange({ ...draft, searchSettings, expectedLength });
      } catch (cause) {
        error = cause instanceof Error ? cause.message : 'Invalid search configuration.';
        onvalidation(error, false);
      }
    });
  });
  const defaultSort = configuredDefaultSort();
  const rankingNotice = defaultSort && defaultSort !== 'relevance'
    ? `Ranking only applies if you set the search results to be sorted by Relevance.` : undefined;
</script>

{#if error}
  <div class="resource-state-notice unavailable" role="alert">
    <span>{error}</span>
    {#if !baseline && !loading}
      {#if draft.profileNames?.length}<ProfilePicker {...profiles} quiet />{/if}
      <button class="button" type="button" onclick={() => retry++}>Retry</button>
    {/if}
  </div>
{/if}
{#if loading || baseline}
  <div class="configuration-content">
    {#if displayedMode}
      <div class:waiting={loading} inert={loading}>
        <SearchConfigPanel mode={displayedMode} bind:conditions {onclose}
          title="New search" notice={searchPanels.resultsShown > 0 ? scopeNotice : undefined} {rankingNotice}
          {profiles}
          onswitchtogeneric={formats => onchange({ ...draftInMode(draft, 'generic'), searchSettings: requiredFormatsSettings(formats) })}
          loadDefaults={async signal => {
            const response = await daemonApi.resolveEffectiveSettings({ job: searchJobDraft(draft), options: { profileNames: draft.profileNames } }, signal);
            const search = response.settings.values.search;
            if (!search) throw new Error('The daemon did not return resolved search settings.');
            return readSearchConditions(search, draft.expectedLength);
          }} />
      </div>
    {/if}
    {#if loading}
      <div class:overlay={displayedMode !== null}><LoadingIndicator label="Resolving search configuration" /></div>
    {/if}
  </div>
{/if}

{#snippet scopeNotice()}
  Applies to your next search.
  <button type="button" class="text-link" data-testid="open-this-search-settings"
    onclick={() => { onclose(); searchPanels.openResultsSettings++; }}>Change this search's settings</button>
{/snippet}

<style>
  .configuration-content { position: relative; }
  .waiting { visibility: hidden; }
  .overlay { position: absolute; inset: 0; display: grid; place-items: center; }
</style>
