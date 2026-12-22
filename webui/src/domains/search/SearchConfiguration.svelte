<script lang="ts">
  import { untrack } from 'svelte';
  import { daemonApi } from '../../api/client';
  import SearchConfigPanel from '../../components/SearchConfigPanel.svelte';
  import { searchPanels } from '../../lib/search-panels.svelte';
  import { configuredDefaultSort } from './model';
  import ProfilePicker from '../../components/ProfilePicker.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import type { Schema } from '../../api/types';
  import { draftInMode, searchJobDraft, type SearchDraft } from './model';
  import type { SearchConditions } from './config-state';
  import { nextEditSession, editedSearchSettings, mergeSearchSettings, readSearchConditions, requiredFormatsSettings, searchExpectedLength, type ConditionSession } from './config-mapping';

  let { draft, active, resolved = $bindable(false), customized = $bindable(false), onchange, onvalidation, onclose }: {
    draft: SearchDraft;
    active: boolean;
    resolved?: boolean;
    customized?: boolean;
    onchange: (value: SearchDraft) => void;
    onvalidation: (message: string | null, pending: boolean) => void;
    onclose: () => void;
  } = $props();
  // The settings a search gets when it sets none itself. The session holds what it sets on top.
  let defaultSettings: Schema<'SearchSettingsPatchDto'> | null = null;
  let session = $state<ConditionSession | null>(null);
  const nextSession = (previous: ConditionSession | null, defaults: Schema<'SearchSettingsPatchDto'>) => nextEditSession(previous, readSearchConditions(defaults),
    readSearchConditions(mergeSearchSettings(defaults, draft.searchSettings ?? {}), draft.expectedLength));
  const carriedBy = (from: Pick<SearchDraft, 'searchSettings' | 'expectedLength'>) => JSON.stringify([from.searchSettings, from.expectedLength]);
  /** What the draft carried when the session last took it in or wrote to it. */
  let carriedKey: string | null = null;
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
  // Auto-profiles see a search's mode, never its text, so typing keeps the resolved settings.
  let queryKey = $derived(JSON.stringify([draft.resultMode, draft.profileNames]));

  $effect(() => {
    const key = queryKey;
    if (validationKey !== key) {
      validationKey = key;
      onvalidation(null, false);
    }
    // Never apply edits using a different query's condition mapping.
    if (loadedKey !== key) resolved = false;
    if (!active) return;
    retry;
    if (untrack(() => loadedKey === key && resolved)) return;
    const snapshot = untrack(() => JSON.parse(JSON.stringify(draft)) as SearchDraft);
    const controller = new AbortController();
    resolved = false;
    error = null;
    loading = true;
    untrack(() => onvalidation('Search configuration is loading.', true));
    const timer = setTimeout(() => { void (async () => {
      const response = await daemonApi.resolveEffectiveSettings(
        { job: searchJobDraft(snapshot), options: { profileNames: snapshot.profileNames } }, controller.signal);
      if (controller.signal.aborted) return;
      defaultSettings = response.settings.values.search ?? null;
      if (!defaultSettings) throw new Error('The daemon did not return resolved search settings.');
      session = nextSession(null, defaultSettings);
      carriedKey = carriedBy(draft);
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
    else if (resolved && session) customized = JSON.stringify(session.values) !== JSON.stringify(session.defaults);
    // Until the settings resolve for this search, as while the panel is closed, any setting the draft carries counts.
    else customized = Boolean(draft.expectedLength || (draft.searchSettings && Object.keys(draft.searchSettings).length));
  });

  // The draft changed elsewhere, as by choosing a suggestion or clearing its text.
  $effect(() => {
    const incoming = carriedBy(draft);
    if (!resolved) return;
    untrack(() => {
      if (incoming === carriedKey) return;
      carriedKey = incoming;
      session = nextSession(session, defaultSettings!);
    });
  });

  $effect(() => {
    const current = JSON.stringify(session?.values);
    if (!resolved || !session) return;
    untrack(() => {
      const { carried, defaults } = session!;
      try {
        const edited = JSON.parse(current) as SearchConditions;
        const searchSettings = editedSearchSettings(draft.resultMode, draft.searchSettings, carried, edited, defaults);
        const expectedLength = searchExpectedLength(edited.track.expectedLength);
        error = null;
        onvalidation(null, false);
        if (JSON.stringify(carried) === current) return;
        session!.carried = edited;
        carriedKey = carriedBy({ searchSettings, expectedLength });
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
    {#if !resolved && !loading}
      {#if draft.profileNames?.length}<ProfilePicker {...profiles} quiet />{/if}
      <button class="button" type="button" onclick={() => retry++}>Retry</button>
    {/if}
  </div>
{/if}
{#if loading || resolved}
  <div class="configuration-content">
    {#if displayedMode && session}
      <div class:waiting={loading} inert={loading}>
        <SearchConfigPanel mode={displayedMode} bind:conditions={session.values} {onclose}
          title="New search" notice={searchPanels.resultsShown > 0 ? scopeNotice : undefined} {rankingNotice}
          {profiles}
          onswitchtogeneric={formats => onchange({ ...draftInMode(draft, 'generic'), searchSettings: requiredFormatsSettings(formats) })}
          loadDefaults={() => session!.defaults} />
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
  .configuration-content > div:only-child:not(.waiting) { min-height: 64px; }
  .resource-state-notice { margin: 16px; }
  .waiting { visibility: hidden; }
  .overlay { position: absolute; inset: 0; display: grid; place-items: center; }
</style>
