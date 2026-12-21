<script lang="ts">
  import {
    createEmptySearchConditions,
    type SearchConditions,
  } from '../domains/search/config-state';
  import {
    SEARCH_BIT_DEPTHS as bitDepths,
    SEARCH_GENERIC_FORMATS as genericFormats,
    AUDIO_EXTENSIONS,
    SEARCH_SAMPLE_RATES as sampleRates,
    SEARCH_CONFIG_FIELDS as fields,
    type SearchConfigTab as ConfigTab,
  } from '../domains/search/config-schema';
  import type { SearchModeFamily, SearchResultMode } from '../domains/search/model';
  import { isGroupSearchMode, searchModeFamily } from '../domains/search/model';
  import { onDestroy, type ComponentProps, type Snippet } from 'svelte';
  import ProfilePicker from './ProfilePicker.svelte';
  import HelpPopover from './HelpPopover.svelte';
  import Notice from './Notice.svelte';
  import SearchFormatControl from './SearchFormatControl.svelte';
  import ManualLink from './ManualLink.svelte';
  import SettingLink from './SettingLink.svelte';
  import IntegerInput from './IntegerInput.svelte';
  import Icon from './Icon.svelte';


  type PanelTab = ConfigTab;

  interface Props {
    mode: SearchResultMode;
    conditions: SearchConditions;
    title?: string;
    profiles?: ComponentProps<typeof ProfilePicker>;
    initialTab?: PanelTab;
    section?: PanelTab;
    embedded?: boolean;
    showActions?: boolean;
    onclose?: () => void;
    /** Offers to pin the panel beside the results, or to let it float again. */
    pin?: { pinned: boolean; onchange: (pinned: boolean) => void };
    configurationFamily?: SearchModeFamily | 'mixed';
    singleItem?: boolean;
    automatic?: boolean;
    loadDefaults: (signal: AbortSignal) => SearchConditions | Promise<SearchConditions>;
    /** A line below the header, such as which search the settings apply to. */
    notice?: Snippet;
    /** Shows these fields once: switches to their tab, scrolls to them and highlights them. A new object repeats it. */
    highlight?: { tab: PanelTab; fields: readonly string[] };
    /** A line below the notice on the Ranking tab. */
    rankingNotice?: string;
    /** False hides the Ranking tab, for a search whose sort ignores ranking. */
    rankingAvailable?: boolean;
    /** Offered when a music search requires only non-audio formats, which it cannot match. */
    onswitchtogeneric?: (formats: string[]) => void;
  }

  let {
    mode,
    conditions = $bindable(),
    title = 'Search configuration',
    profiles,
    initialTab = 'conditions',
    section,
    embedded = false,
    showActions = true,
    onclose,
    pin,
    configurationFamily,
    singleItem = true,
    automatic = false,
    loadDefaults,
    notice,
    highlight,
    rankingNotice,
    rankingAvailable = true,
    onswitchtogeneric,
  }: Props = $props();

  const panelId = $props.id();
  let family = $derived(configurationFamily ?? searchModeFamily(mode));
  let genericMode = $derived(family === 'generic');
  // Music searches name the field after what they match: audio files.
  const formatsLabel = (tab: 'conditions' | 'ranking'): string => genericMode ? fields.formats[tab].label
    : tab === 'conditions' ? 'Audio formats' : 'Preferred audio formats';
  let onlyNonAudioFormats = $derived(!genericMode && conditions.common.formats.length > 0
    && conditions.common.formats.every(format => !AUDIO_EXTENSIONS.has(format.trim().replace(/^\./, '').toLowerCase())));
  let groupMode = $derived(isGroupSearchMode(mode));
  let activeTab = $state<PanelTab>('conditions');
  $effect(() => { activeTab = section ?? initialTab; });
  $effect(() => { if (!rankingAvailable && activeTab === 'ranking') activeTab = 'conditions'; });
  let flow = $state<HTMLElement>();
  let highlighted: Props['highlight'];
  $effect(() => {
    const request = highlight;
    if (!request || request === highlighted || (request.tab === 'ranking' && !rankingAvailable)) return;
    if (activeTab !== request.tab) { activeTab = request.tab; return; }
    // The tab switch renders after this runs: wait for the requested tab's flow.
    if (flow?.dataset.tab !== request.tab) return;
    highlighted = request;
    const targets = request.fields.flatMap(field => [...flow!.querySelectorAll<HTMLElement>(`[data-config-field="${field}"]`)]);
    targets[0]?.scrollIntoView({ block: 'nearest' });
    // A format has no field of its own: its pressed button stands for it.
    targets.map(target => target.querySelector<HTMLElement>('input, select, button[aria-pressed="true"]')).find(Boolean)?.focus({ preventScroll: true });
    for (const target of targets) {
      target.classList.remove('config-highlight');
      void target.offsetWidth;
      target.classList.add('config-highlight');
    }
  });
  let requiredTrackTitle = $state('');
  // One "Track count" field sets both bounds; differing bounds always show split.
  let trackCountSplit = $state(false);
  let trackCountSplitShown = $derived(trackCountSplit || conditions.album.minTrackCount !== conditions.album.maxTrackCount);
  function setTrackCount(value: number | null): void {
    conditions.album.minTrackCount = value;
    conditions.album.maxTrackCount = value;
  }
  function mergeTrackCount(): void {
    trackCountSplit = false;
    setTrackCount(conditions.album.minTrackCount ?? conditions.album.maxTrackCount);
  }

  let resetting = $state(false);
  let resetError = $state<string | null>(null);
  let resetRequest: AbortController | undefined;
  onDestroy(() => resetRequest?.abort());

  function replaceTab(values: SearchConditions, tab: PanelTab): void {
    // Copy resolved defaults: editing this panel must never mutate its baseline.
    const next = JSON.parse(JSON.stringify(values)) as SearchConditions;
    if (tab === 'conditions') {
      next.ranking = conditions.ranking;
      if (!singleItem) {
        next.album.requiredTrackTitles = conditions.album.requiredTrackTitles;
        next.track.expectedLength = conditions.track.expectedLength;
      }
      conditions = next;
      requiredTrackTitle = '';
    } else {
      conditions.ranking = next.ranking;
    }
  }

  export function clearActiveTab(): void {
    resetError = null;
    replaceTab(createEmptySearchConditions(), activeTab);
  }

  export async function resetActiveTab(): Promise<void> {
    const tab = activeTab;
    const request = new AbortController();
    resetRequest = request;
    resetting = true;
    resetError = null;
    try {
      const defaults = await loadDefaults(request.signal);
      if (!request.signal.aborted) replaceTab(defaults, tab);
    } catch (error) {
      if (!request.signal.aborted)
        resetError = error instanceof Error ? error.message : 'Could not load default settings.';
    } finally {
      if (!request.signal.aborted) resetting = false;
    }
  }

  function addRequiredTrackTitle(): void {
    const trackTitle = requiredTrackTitle.trim();
    if (!trackTitle || conditions.album.requiredTrackTitles.includes(trackTitle)) return;
    conditions.album.requiredTrackTitles = [...conditions.album.requiredTrackTitles, trackTitle];
    requiredTrackTitle = '';
  }

  function removeRequiredTrackTitle(trackTitle: string): void {
    conditions.album.requiredTrackTitles = conditions.album.requiredTrackTitles.filter((item) => item !== trackTitle);
  }
</script>

{#snippet fieldHelp(field: { label: string; help: readonly string[] }, testId: string)}
  <HelpPopover title={field.label} {testId}>
    {#each field.help as paragraph}<span>{paragraph}</span>{/each}
  </HelpPopover>
{/snippet}

<!-- One field with two ends. -->
{#snippet range(label: string, unit: string | null, ends: Snippet)}
  <div class="search-config-field" role="group" aria-label={label}>
    <span>{label}{#if unit}<small>, {unit}</small>{/if}</span>
    <div class="field-group range-field">{@render ends()}</div>
  </div>
{/snippet}

<!-- The same bitrate, sample rate and bit depth ranges, as required limits or as preferences. -->
{#snippet qualityRanges(values: SearchConditions['ranking']['common'], tab: 'conditions' | 'ranking')}
  {#snippet bitrate()}
    {#each ['minBitrate', 'maxBitrate'] as const as field, index}
      <div data-config-field={field}><IntegerInput bind:value={values[field]} aria-label={`${fields[field][tab].label} kbps`} placeholder={index ? 'Max' : 'Min'} /></div>
    {/each}
  {/snippet}
  {#snippet sampleRate()}
    {#each ['minSampleRate', 'maxSampleRate'] as const as field, index}
      <div data-config-field={field} data-end={index ? 'Max' : 'Min'}>
        <select class="field" class:unset={values[field] === null} aria-label={`${fields[field][tab].label} kHz`} bind:value={values[field]}>
          <option value={null}>Any</option>
          {#each sampleRates as rate}<option value={rate.value}>{rate.value / 1000}</option>{/each}
        </select>
      </div>
    {/each}
  {/snippet}
  {#snippet bitDepth()}
    {#each ['minBitDepth', 'maxBitDepth'] as const as field, index}
      <div data-config-field={field} data-end={index ? 'Max' : 'Min'}>
        <select class="field" class:unset={values[field] === null} aria-label={fields[field][tab].label} bind:value={values[field]}>
          <option value={null}>Any</option>
          {#each bitDepths as depth}<option value={depth}>{depth}</option>{/each}
        </select>
      </div>
    {/each}
  {/snippet}
  {@render range('Bitrate', 'kbps', bitrate)}
  {@render range('Sample rate', 'kHz', sampleRate)}
  {@render range('Bit depth', null, bitDepth)}
{/snippet}

<!-- What a result's names must match, or are preferred to: the two tabs hold the same section. -->
{#snippet matching(tab: 'conditions' | 'ranking')}
  {@const set = tab === 'conditions' ? conditions : conditions.ranking}
  <section class="search-config-section">
    <h3>Matching</h3>
    <div class="search-config-fields checks">
      <div class="config-check-with-help">
        <label class="config-check" data-config-field="strictArtist"><input type="checkbox" bind:checked={set.common.strictArtist} /> {fields.strictArtist[tab].label}</label>
        {@render fieldHelp(fields.strictArtist[tab], `strict-artist-${tab}-help`)}
      </div>
      {#if family === 'track' || family === 'mixed'}
        <div class="config-check-with-help">
          <label class="config-check" data-config-field="strictTitle"><input type="checkbox" data-testid={`strict-title-${tab}`} bind:checked={set.track.strictTitle} /> {fields.strictTitle[tab].label}</label>
          {@render fieldHelp(fields.strictTitle[tab], `strict-title-${tab}-help`)}
        </div>
      {/if}
      {#if family === 'album' || family === 'mixed'}
        <div class="config-check-with-help">
          <label class="config-check" data-config-field="strictAlbum"><input type="checkbox" bind:checked={set.album.strictAlbum} /> {fields.strictAlbum[tab].label}</label>
          {@render fieldHelp(fields.strictAlbum[tab], `strict-album-${tab}-help`)}
        </div>
        {#if tab === 'ranking'}
          <label class="config-check"><input type="checkbox" data-testid="prefer-common-track-count" bind:checked={conditions.ranking.preferCommonTrackCount} /> {fields.preferCommonTrackCount.ranking.label}</label>
        {/if}
      {/if}
    </div>
  </section>
{/snippet}

{#snippet songLength(tab: 'conditions' | 'ranking')}
  {@const set = tab === 'conditions' ? conditions : conditions.ranking}
  {#if family === 'track' || family === 'mixed'}
    <section class="search-config-section">
      <h3>Song length</h3>
      <div class="search-config-fields">
        {#if tab === 'conditions' && singleItem}
          <label class="search-config-field" data-config-field="expectedLength">
            <span>{fields.expectedLength.conditions.label}<small>, sec</small></span>
            <IntegerInput bind:value={conditions.track.expectedLength} placeholder="Any" />
          </label>
        {/if}
        <label class="search-config-field" data-config-field="lengthTolerance">
          <!-- In the section named for it, the short label says enough on both tabs. -->
          <span>{fields.lengthTolerance.conditions.label}<small>, sec</small></span>
          <IntegerInput bind:value={set.track.lengthTolerance} placeholder="Off" />
        </label>
        {#if tab === 'conditions'}
          <div class="config-check-with-help">
            <label class="config-check" data-config-field="acceptNoLength"><input type="checkbox" bind:checked={conditions.track.acceptNoLength} /> {fields.acceptNoLength.conditions.label}</label>
            {@render fieldHelp(fields.acceptNoLength.conditions, 'unknown-length-help')}
          </div>
        {/if}
      </div>
    </section>
  {/if}
{/snippet}

{#snippet peers(tab: 'conditions' | 'ranking')}
  {@const values = tab === 'conditions' ? conditions.common : conditions.ranking.common}
  <section class="search-config-section">
    <h3>Peers</h3>
    <div class="search-config-fields">
      {#each ['allowedUsers', 'bannedUsers'] as const as field}
        <label class="search-config-field" data-config-field={field}><span>{fields[field][tab].label}</span><input class="field" type="text" bind:value={values[field]} placeholder="e.g. user1, user2" /></label>
      {/each}
      {#if !automatic}
        <label class="config-check" data-config-field="excludeLocked"><input type="checkbox" bind:checked={values.excludeLocked} /> {fields.excludeLocked[tab].label}</label>
      {/if}
    </div>
  </section>
{/snippet}

<div class="search-config" class:embedded>
{#if !embedded}
  <header class="search-config-header">
    <strong>{title}</strong>
    {#if showActions || profiles}
      <div class="search-config-header-tools">
        {#if profiles}<ProfilePicker {...profiles} quiet />{/if}
        {#if showActions}
          <div class="search-config-actions quiet-buttons">
            <button class="button secondary" type="button" data-testid="search-config-clear" disabled={resetting} onclick={clearActiveTab}>Clear</button>
            <button class="button secondary" type="button" data-testid="search-config-reset" disabled={resetting} onclick={resetActiveTab}>Reset</button>
          </div>
        {/if}
      </div>
    {/if}
    {#if pin}
      <button type="button" class="button quiet search-config-close" data-testid="search-config-pin" aria-pressed={pin.pinned}
        aria-label={pin.pinned ? 'Unpin from the side' : 'Pin to the side'} title={pin.pinned ? 'Unpin from the side' : 'Pin to the side'}
        onclick={() => pin.onchange(!pin.pinned)}><Icon name="pin" /></button>
    {/if}
    {#if onclose}
      <button type="button" class="button quiet search-config-close" aria-label="Close search configuration" onclick={onclose}><Icon name="x" /></button>
    {/if}
    <nav class="segmented-control search-config-tabs" aria-label="Search configuration sections">
      <button type="button" class:active={activeTab === 'conditions'} aria-current={activeTab === 'conditions' ? 'page' : undefined} onclick={() => (activeTab = 'conditions')}>Filtering</button>
      {#if rankingAvailable}<button type="button" class:active={activeTab === 'ranking'} aria-current={activeTab === 'ranking' ? 'page' : undefined} onclick={() => (activeTab = 'ranking')}>Ranking</button>{/if}
    </nav>
    <HelpPopover title="Filtering and ranking" testId="search-config-tabs-help">
      {#snippet children()}
        <span>Filtering hides results that don't meet a condition. Ranking keeps every result and orders them by your preferences. Ranking is only available when using "Relevance" sorting.</span>
        <span><SettingLink section="format" onfollow={onclose}>Edit defaults</SettingLink> · <ManualLink topic="rankingAndFiltering">Docs</ManualLink></span>
      {/snippet}
    </HelpPopover>
  </header>
{/if}
{#if notice}<p class="search-config-notice">{@render notice()}</p>{/if}
{#if rankingNotice && activeTab === 'ranking'}<p class="search-config-notice" data-testid="ranking-sort-notice">{rankingNotice}</p>{/if}
{#if resetError}<Notice variant="unavailable">{resetError}</Notice>{/if}

<!-- A new element for each tab: a highlight waits for the one of its tab. -->
{#key activeTab}
<div class="search-config-flow" data-tab={activeTab} bind:this={flow}>
{#if activeTab === 'conditions'}
  <section class="search-config-section">
    <h3>{genericMode ? 'File conditions' : 'Audio quality'}</h3>
    <div class="search-config-fields">
      <div data-config-field="formats" role="group" aria-label={formatsLabel('conditions')}><SearchFormatControl
        bind:values={conditions.common.formats}
        ariaLabel="Comma-separated required formats"
        idPrefix="search-config-conditions"
        suggestions={genericMode ? genericFormats : undefined}
        customPlaceholder={genericMode ? 'pdf, epub, zip, txt…' : undefined}
      />
      {#if onlyNonAudioFormats && onswitchtogeneric}
        <p class="search-config-notice field-notice" data-testid="generic-formats-notice">
          Track and album searches only match audio files.
          <button type="button" class="text-link" data-testid="switch-to-generic" onclick={() => onswitchtogeneric([...conditions.common.formats])}>Switch to generic mode</button> to find other file types.
        </p>
      {/if}</div>

      {@render qualityRanges(conditions.common, 'conditions')}

      {#if !genericMode}
        <div class="config-check-with-help">
          <label class="config-check" data-config-field="rejectUnknownMetadata"><input type="checkbox" bind:checked={conditions.common.rejectUnknownMetadata} /> {fields.rejectUnknownMetadata.conditions.label}</label>
          {@render fieldHelp(fields.rejectUnknownMetadata.conditions, 'unknown-metadata-help')}
        </div>
        {#if family === 'album' || family === 'mixed'}
          <div class="config-check-with-help">
            <label class="config-check" data-config-field="strictAlbumQuality"><input type="checkbox" bind:checked={conditions.album.strictAlbumQuality} /> {fields.strictAlbumQuality.conditions.label}</label>
            {@render fieldHelp(fields.strictAlbumQuality.conditions, 'album-quality-help')}
          </div>
        {/if}
      {/if}
    </div>
  </section>

  {#if !genericMode}{@render matching('conditions')}{/if}
  {@render songLength('conditions')}

  {#if family === 'album' || family === 'mixed'}
    <section class="search-config-section">
      <h3>Album structure</h3>
      <div class="search-config-fields">
        {#if trackCountSplitShown}
          <div class="search-config-field" role="group" aria-label={fields.trackCount.conditions.label}>
            <span>{fields.trackCount.conditions.label}</span>
            <div class="field-group range-field">
              <div data-config-field="minTrackCount"><IntegerInput bind:value={conditions.album.minTrackCount} aria-label={fields.minTrackCount.conditions.label} placeholder="Min" /></div>
              <div data-config-field="maxTrackCount"><IntegerInput bind:value={conditions.album.maxTrackCount} aria-label={fields.maxTrackCount.conditions.label} placeholder="Max" /></div>
              <button type="button" class="button quiet track-count-mode" data-action="merge-track-count"
                aria-label="Use one track count" title="Use one track count"
                onclick={mergeTrackCount}><Icon name="search-merge" /></button>
            </div>
          </div>
        {:else}
          <div class="search-config-field" data-config-field="trackCount">
            <label for={`${panelId}-track-count`}>{fields.trackCount.conditions.label}</label>
            <div class="field-group range-field">
              <div><IntegerInput id={`${panelId}-track-count`} placeholder="Any" bind:value={() => conditions.album.minTrackCount, setTrackCount} /></div>
              <button type="button" class="button quiet track-count-mode" data-action="split-track-count"
                aria-label="Set min and max track counts" title="Set min and max track counts"
                onclick={() => (trackCountSplit = true)}><Icon name="search-split" /></button>
            </div>
          </div>
        {/if}

        {#if singleItem}
          <div class="search-config-field" data-config-field="requiredTrackTitle">
            <label for={`${panelId}-required-track-title`}>{fields.requiredTrackTitle.conditions.label}</label>
            <div class="required-track-row">
              <input class="field" id={`${panelId}-required-track-title`}
                value={requiredTrackTitle}
                placeholder="Song Name"
                oninput={(event) => (requiredTrackTitle = (event.currentTarget as HTMLInputElement).value)}
                onkeydown={(event) => {
                  if (event.key === 'Enter') {
                    event.preventDefault();
                    addRequiredTrackTitle();
                  }
                }}
              />
              <button class="button" type="button" onclick={addRequiredTrackTitle}>Add</button>
            </div>
            {#if conditions.album.requiredTrackTitles.length}
              <div class="required-track-pills">
                {#each conditions.album.requiredTrackTitles as trackTitle}
                  <button class="button" type="button" onclick={() => removeRequiredTrackTitle(trackTitle)}>{trackTitle} ×</button>
                {/each}
              </div>
            {/if}
          </div>
        {/if}
      </div>
    </section>
  {/if}

  {#if groupMode}
    <section class="search-config-section">
      <h3>Grouping</h3>
      <div class="search-config-fields">
        <label class="search-config-field" data-config-field="minShares"><span>{fields.minShares.conditions.label}</span><IntegerInput bind:value={conditions.group.minShares} /></label>
        <label class="search-config-field" data-config-field="groupLengthTolerance"><span>{fields.groupLengthTolerance.conditions.label}<small>, sec</small></span><IntegerInput bind:value={conditions.group.lengthTolerance} /></label>
      </div>
    </section>
  {/if}
{:else}
  <section class="search-config-section">
    <h3>{genericMode ? 'File ranking' : 'Audio ranking'}</h3>
    <div class="search-config-fields">
      <div data-config-field="formats" role="group" aria-label={formatsLabel('ranking')}><SearchFormatControl
        bind:values={conditions.ranking.common.formats}
        ariaLabel="Comma-separated preferred formats"
        idPrefix="search-config-ranking"
        suggestions={genericMode ? genericFormats : undefined}
        customPlaceholder={genericMode ? 'pdf, epub, zip, txt…' : undefined}
      /></div>
      {@render qualityRanges(conditions.ranking.common, 'ranking')}
    </div>
  </section>
  {#if !genericMode}{@render matching('ranking')}{/if}
  {@render songLength('ranking')}
{/if}
{@render peers(activeTab)}
</div>
{/key}
</div>
