<script lang="ts">
  import MenuButton from '../../components/MenuButton.svelte';
  import ProfilePicker from '../../components/ProfilePicker.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import { onMount, tick, untrack } from 'svelte';
  import Icon from '../../components/Icon.svelte';
  import Modal from '../../components/Modal.svelte';
  import DownloadOptionsPanel from '../../components/DownloadOptionsPanel.svelte';
  import SearchConfigPanel from '../../components/SearchConfigPanel.svelte';
  import SettingsRows from '../../components/SettingsRows.svelte';
  import SearchField from '../../components/SearchField.svelte';
  import { searchModeFamily, type SearchDraft } from '../search/model';
  import { searchExpectedLength } from '../search/config-mapping';
  import { buildDownloadOptionsPatch, mergeSettingsPatch, type DownloadOptions } from './download-options';
  import { clearSection, editedSettings, nextSettingsSessions, resetSection, resolveSettings, settingsRows, withoutSettings, type SettingsEdits, type SettingsSection, type SettingsSessions } from './settings-edits';
  import JobTypeNav, { jobChoiceMetadata } from './JobTypeNav.svelte';
  import JobInputs from './JobInputs.svelte';
  import HelpPopover from '../../components/HelpPopover.svelte';
  import ManualLink from '../../components/ManualLink.svelte';
  import SettingLink from '../../components/SettingLink.svelte';
  import LoadMoreButton from '../../components/LoadMoreButton.svelte';
  import IndexDownload from '../../components/IndexDownload.svelte';
  import CsvMapping from './CsvMapping.svelte';
  import ImportOptionsPanel from './ImportOptions.svelte';
  import type { JobSummaryDto, Schema } from '../../api/types';
  import { daemonApi } from '../../api/client';
  import { PreviewController, previewNeedsReview, type PreviewState } from './preview-controller';
  import { ReviewSelection } from './review-selection.svelte';
  import { keyboardList } from '../../lib/keyboard';
  import { applyProfileInput, profileInputDefaults, buildJobPreviewRequest, buildJobSettingsRequest, createNewJobDraft, type NewJobChoice, type NewJobDraft, type NewJobStart, type WishlistTarget } from './submission';
  import { givesOtherItems, givesOtherReleases, isLastFormat, releaseFormats, releaseKinds, releaseTypesLabel, withReleaseType, type ArtistReleases, type ImportOptions } from './import-options';
  import { jobKindLabel, kindMark } from './kind';
  import { basename } from '../presentation/items';

  let { connected, start = null, wishlist = null, searchCompletions = null, indexRelations = null, onclose, onstarted, onsaved, onreplaced, oncommittingchange }: {
    connected: boolean; onclose: () => void; start?: NewJobStart | null;
    /** The dialog adds an item to this wishlist, or edits one of its items, and starts nothing itself. */
    wishlist?: WishlistTarget | null;
    /** The daemon's search suggestions, for the song and album field. */
    searchCompletions?: Schema<'SearchCompletionsStateDto'> | null;
    /** What the daemon knows of every artist's releases, which the artist choice needs: null while that is off. */
    indexRelations?: Schema<'IndexRelationsStateDto'> | null;
    onstarted: (rootJobId: string) => void; onsaved?: () => void;
    /** The job the dialog was opened to replace runs again, as this one. */
    onreplaced?: (job: JobSummaryDto) => void; oncommittingchange: (committing: boolean) => void;
  } = $props();
  // An item starts from its wishlist's settings and stores only what it changes.
  const target = untrack(() => wishlist);
  const wishlistSettings = target?.wishlist.settings;
  const searchOnly = wishlistSettings?.onFound === 'SearchOnly';
  const heading = target ? target.itemId ? 'Edit wishlist item' : `Add to ${wishlistSettings!.name}` : 'Run an automatic download';
  let saving = $state(false);
  const initial = untrack(() => start);
  const replaces = initial?.replaces;
  let draft = $state(initial ? { ...initial.draft } : createNewJobDraft());
  // The dialog has two screens: what to download, then that one job. Opened with a job, it starts on the second.
  let picking = $state(!initial);
  let chosen = $state(Boolean(initial));
  let composer = $state<HTMLElement>();
  // The second screen is never shorter than the first was: the dialog does not shrink on the way in.
  let pickerHeight = $state(0);
  const initialChoice = untrack(() => draft.choice);
  // Settings the dialog was opened with belong to that kind of job. It carries those
  // that no section's Reset has taken back.
  let keptSettings = $state.raw(initial?.settings);
  let openedSettings = $derived(draft.choice === initialChoice ? initial?.settings : undefined);
  let carriedSettings = $derived(draft.choice === initialChoice ? keptSettings : undefined);
  // The song or album as the search field holds it: one text, or artist and title apart.
  function searchField(from: NewJobDraft): SearchDraft {
    const subject = from.choice === 'album' ? from.album : from.title;
    return { resultMode: from.choice === 'album' ? 'album' : 'track', expectedLength: from.expectedLength,
      ...(from.artist ? { mode: 'split', query: '', artist: from.artist, title: subject } : { mode: 'simple', query: subject, artist: '', title: '' }) };
  }
  let field = $state(searchField(initial?.draft ?? createNewJobDraft()));
  let suggestion = $derived(draft.choice === 'song' || draft.choice === 'album' ? field.searchSettings : undefined);
  // The job's own settings before the edits: what it was opened with, and a suggestion's.
  let ownSettings = $derived(suggestion ? mergeSettingsPatch(carriedSettings, { search: suggestion }) : carriedSettings);
  const openedLength = initialChoice === 'song' ? initial?.draft.expectedLength : undefined;
  let expectedLength = $derived(draft.expectedLength);
  // The draft was replaced from elsewhere: the field shows it, keeping what it holds when that is the same text.
  function showDraftInField(): void {
    const next = searchField(draft);
    const same = (one: SearchDraft, other: SearchDraft) => one.resultMode === other.resultMode
      && (one.mode === 'split' ? one.artist : '') === (other.mode === 'split' ? other.artist : '')
      && (one.mode === 'split' ? one.title : one.query) === (other.mode === 'split' ? other.title : other.query);
    if (!same(field, next)) field = next;
  }
  // An artist carried over from a search still has to be chosen: its suggestions show at once.
  let searchEngaged = $state(initial?.draft.choice === 'artist' && !initial.draft.artistId);
  function changeField(next: SearchDraft): void {
    if (preview.committing) return;
    const album = searchModeFamily(next.resultMode) === 'album';
    const subject = next.mode === 'split' ? next.title : next.query;
    field = next;
    change({ ...draft, choice: album ? 'album' : 'song', artist: next.mode === 'split' ? next.artist : '',
      title: album ? '' : subject, album: album ? subject : draft.choice === 'song' ? draft.album : '', expectedLength: next.expectedLength });
  }
  let choiceMetadata = $derived(jobChoiceMetadata(draft.choice));
  let profileNames = $state<string[]>([...(initial?.profileNames ?? [])]);
  let appliedProfiles = $state<Schema<'AppliedProfileDto'>[]>([]);
  let optionsTab = $state<SettingsSection | null>(null);
  let preview = $state<PreviewState>({ summary: null, loading: false, branches: new Map(), error: null });
  type ConditionFamily = SettingsEdits['family'];
  // Conditions are kept for each kind of job; the rest is shared by all.
  let conditionSessions = $state<Record<ConditionFamily, SettingsSessions['conditions'] | null>>({ track: null, album: null, mixed: null });
  const conditionFingerprints = new Map<ConditionFamily, string>();
  let family = $derived<ConditionFamily>(draft.choice === 'song' ? 'track' : draft.choice === 'album' ? 'album' : 'mixed');
  let conditionSession = $derived(conditionSessions[family]);
  let sessions = $state<Omit<SettingsSessions, 'conditions'> | null>(null);
  let reviewedDownloadOptions: DownloadOptions | null = null;
  let settingsLoading = $state(false);
  let settingsReady: Promise<void> = Promise.resolve();
  let preparing = $state(false);
  let stopped = false;
  let settingsError = $state<Error | null>(null);
  let settingsRetry = $state(0);
  let downloadCapabilities = $derived({ albumFolderEnrichment: draft.choice !== 'song' && draft.choice !== 'soulseek-link', playlistOutput: ['artist', 'spotify', 'youtube', 'soundcloud', 'bandcamp', 'musicbrainz', 'csv', 'list'].includes(draft.choice), nameFormat: true, libraryCheck: draft.choice !== 'soulseek-link' });
  // The source is an artist, of whom there is a choice of what to get.
  let artistSource = $derived(draft.choice === 'artist' || draft.choice === 'musicbrainz' && /musicbrainz\.org\/artist\//i.test(draft.source));
  let artistReleases = $derived(sessions?.artistReleases.values);
  function chooseArtistReleases(value: ArtistReleases): void { invalidatePreview(); sessions!.artistReleases.values = value; }
  let hasImportOptions = $derived(['artist', 'spotify', 'youtube', 'soundcloud', 'bandcamp', 'musicbrainz', 'csv', 'list'].includes(draft.choice));
  // What to get of an artist is asked of an artist only, so it is not among the import
  // options, which every source has: there it would reach sources that never showed it.
  let edits = $derived<SettingsEdits>({ family, capabilities: downloadCapabilities, download: sessions?.download,
    conditions: draft.choice !== 'soulseek-link' && conditionSession || undefined,
    imports: hasImportOptions ? sessions?.imports : undefined, csv: draft.choice === 'csv' ? sessions?.csv : undefined,
    artistReleases: artistSource ? sessions?.artistReleases : undefined });
  let sections = $derived(settingsRows(edits, [...(hasImportOptions ? ['import' as const] : []),
    ...(draft.choice !== 'soulseek-link' ? ['filtering' as const, 'ranking' as const] : []), 'download']));
  let fileName = $state('');
  let uploading = $state(false);
  let error = $state<Error | null>(null);
  let automaticStart = false;
  const review = new ReviewSelection(() => preview, () => target?.itemId, () => asksNewOnly ? newOnly : undefined);
  let upload: AbortController | null = null;
  const controller = new PreviewController();
  let valid = $derived(draft.choice === 'artist' ? Boolean(draft.artistId) && Boolean(indexRelations?.ready)
    : draft.choice === 'song' ? Boolean(draft.title.trim())
    : draft.choice === 'album' ? Boolean(draft.album.trim())
    : draft.choice === 'csv' || draft.choice === 'list' ? (draft.fileInput === 'path' ? Boolean(draft.source.trim()) : Boolean(draft.artifactId))
    : draft.choice === 'spotify' && draft.spotifyInput !== 'url' || Boolean(draft.source.trim()));
  let needsReview = $derived(previewNeedsReview(preview));
  let busy = $derived(saving || uploading || !sessions || preparing || Boolean(settingsError) || preview.loading || (preview.summary?.state === 'Planning' && !needsReview) || Boolean(preview.committing));
  $effect(() => {
    oncommittingchange(Boolean(preview.committing) || saving);
    return () => oncommittingchange(false);
  });
  // Wanting an artist's later releases only: what is listed now starts out excluded. Asked where it decides
  // something: of an artist being added, and of an item once it is changed to list something else.
  let newOnly = $state(target?.newOnly ?? false);
  // What decides the item's listing as the dialog opened. A profile chosen since changes it as an edit does.
  let listedBy = $state.raw<{ releases: ArtistReleases; imports: ImportOptions } | null>(null);
  let listsElse = $derived(draft.choice !== initialChoice || draft.artistId !== initial?.draft.artistId || draft.source !== initial?.draft.source
    || Boolean(sessions && listedBy && (givesOtherReleases(sessions.artistReleases.values, listedBy.releases)
      || givesOtherItems(sessions.imports.values, listedBy.imports))));
  let asksNewOnly = $derived(Boolean(target && artistSource && (!target.itemId || listsElse)));
  // Choosing everything in a review is not new releases only, and choosing nothing is. In between the rows
  // chosen are exceptions to it.
  function reviewChanged(): void {
    if (!asksNewOnly) return;
    if (!review.selectedCount) newOnly = true;
    else if (review.selectedCount === Number(preview.summary?.selectableNodeCount)) newOnly = false;
  }
  function beginReviewRange() {
    const apply = review.beginRange();
    return (rows: HTMLElement[], selected: boolean) => { apply(rows.map(row => row.dataset.keyboardItem!), selected); reviewChanged(); };
  }
  let previewReady = $derived(preview.summary?.state === 'Ready' || preview.summary?.state === 'PartiallyReady');
  let committable = $derived(connected && !needsReview && previewReady);
  $effect(() => {
    if (connected) untrack(() => void controller.recheckReady());
  });
  const expiry = $derived(committable ? preview.summary?.expiresAtUtc : null);
  $effect(() => {
    if (!expiry) return;
    const delay = Date.parse(expiry) - Date.now();
    if (delay > 0) {
      const timer = setTimeout(() => void controller.recheckReady(), delay);
      return () => clearTimeout(timer);
    }
  });

  function previewNodeTitle(node: Schema<'JobPreviewNodeDto'>): string {
    if (node.kind === 'Song' && node.songQuery) {
      const title = [node.songQuery.artist, node.songQuery.title].filter(Boolean).join(' — ');
      if (title) return title;
    }
    if (node.kind === 'Album' && node.albumQuery) {
      const title = [node.albumQuery.artist, node.albumQuery.album].filter(Boolean).join(' — ');
      if (title) return title;
    }
    const title = node.queryText ?? node.itemName;
    if (node.kind === 'Extract' && title && (node.inputType === 'CSV' || node.inputType === 'List')) return basename(title);
    return title ?? previewNodeType(node);
  }

  /** The one list an import read, once its branch is loaded. */
  function soleList(node: Schema<'JobPreviewNodeDto'>): Schema<'JobPreviewNodeDto'> | null {
    if (node.kind !== 'Extract' || Number(node.directChildCount) !== 1) return null;
    const only = preview.branches.get(node.ref)?.items;
    return only?.length === 1 && only[0]!.kind === 'JobList' && !only[0]!.failureMessage ? only[0]! : null;
  }

  function previewNodeType(node: Schema<'JobPreviewNodeDto'>): string {
    if (node.kind !== 'Extract') return jobKindLabel(node.kind);
    switch (node.inputType) {
      case 'String': return 'Text';
      case 'SoulseekLink': return 'Soulseek link';
      default: return node.inputType ?? 'Source';
    }
  }

  // As text, so that the settings are only read again when what they depend on changed.
  let settingsRequest = $derived(JSON.stringify(buildJobSettingsRequest(draft)));
  $effect(() => {
    settingsRetry;
    const request = JSON.parse(settingsRequest) as Schema<'JobRequestDto'>;
    const lengths = family === 'track' ? { opened: openedLength, carried: expectedLength } : {};
    const requestedProfiles = [...profileNames];
    const opened = openedSettings;
    const own = ownSettings;
    const requestFamily = family;
    const abort = new AbortController();
    let settled!: () => void;
    settingsReady = new Promise<void>((resolve) => { settled = resolve; });
    const timer = untrack(() => {
      settingsLoading = true;
      settingsError = null;
      // Refresh in the background; explicit actions await this request before planning.
      return setTimeout(async () => {
        try {
          const resolved = await resolveSettings({ ...request,
            options: { profileNames: [...(wishlistSettings?.profileNames ?? []), ...requestedProfiles],
              downloadSettings: wishlistSettings?.downloadSettings } }, opened, own, abort.signal);
          if (abort.signal.aborted) return;
          appliedProfiles = resolved.carried.appliedProfiles;
          const { conditions, ...others } = nextSettingsSessions({ ...sessions, conditions: conditionSessions[requestFamily] ?? undefined }, resolved, lengths);
          conditionFingerprints.set(requestFamily, JSON.stringify(conditions.values));
          conditionSessions = { ...conditionSessions, [requestFamily]: conditions };
          listedBy ??= { releases: others.artistReleases.opened, imports: others.imports.opened };
          sessions = others;
        } catch (cause) {
          if (!abort.signal.aborted) settingsError = cause instanceof Error ? cause : new Error(String(cause));
        } finally { if (!abort.signal.aborted) settingsLoading = false; settled(); }
      }, sessions ? 200 : 0);
    });
    return () => { clearTimeout(timer); abort.abort(); settled(); };
  });

  $effect(() => {
    const currentFamily = family;
    const values = conditionSessions[currentFamily]?.values;
    if (!values) return;
    const fingerprint = JSON.stringify(values);
    const previous = conditionFingerprints.get(currentFamily);
    if (previous !== undefined && previous !== fingerprint) untrack(invalidatePreview);
    conditionFingerprints.set(currentFamily, fingerprint);
  });

  onMount(() => {
    const unsubscribe = controller.subscribe((state) => {
      preview = state;
      // A review of a wishlist item starts from what the item excludes now.
      review.showExcluded().catch(cause => {
        error = new Error(`What this item excludes could not be loaded. Review it again. ${cause instanceof Error ? cause.message : String(cause)}`);
      });
      if (automaticStart && (state.summary?.state === 'Ready' || state.summary?.state === 'PartiallyReady')) {
        automaticStart = false;
        void controller.commit({ mode: 'AllExcept', refs: [] });
      }
      if (state.receipt?.rootJobId) onstarted(state.receipt.rootJobId);
    });
    return () => { stopped = true; unsubscribe(); controller.stop(); upload?.abort(); };
  });

  function change(next: NewJobDraft): void {
    if (preview.committing) return;
    invalidatePreview();
    if (next.choice !== draft.choice || next.fileInput !== draft.fileInput) {
      upload?.abort(); upload = null; uploading = false; fileName = '';
      next = { ...next, artifactId: null };
    }
    draft = next;
  }

  let beforeProfile: { draft: NewJobDraft; fileName: string } | null = null;
  function selectProfiles(names: string[], catalog: Schema<'ProfileSummaryDto'>[]): void {
    if (preview.committing) return;
    const previous = profileInputDefaults(profileNames, catalog);
    const next = profileInputDefaults(names, catalog);
    profileNames = names;
    if (next.input === previous.input && next.type === previous.type) {
      invalidatePreview();
      return;
    }
    if (!next.input && !next.type) {
      invalidatePreview();
      if (beforeProfile) {
        upload?.abort();
        upload = null;
        uploading = false;
        draft = beforeProfile.draft;
        showDraftInField();
        fileName = beforeProfile.fileName;
        beforeProfile = null;
      }
      return;
    }
    beforeProfile ??= { draft: { ...draft }, fileName };
    const base = !next.input && previous.input ? beforeProfile.draft : draft;
    const input = next.resolvedType && next.input === previous.input ? undefined : next.input?.input ?? undefined;
    const updated = applyProfileInput(base, input, next.resolvedType);
    if (updated) change(updated);
    else {
      change(createNewJobDraft());
      error = new Error('Unrecognized profile input. Select a job type and enter its source.');
    }
    // A profile replaced the draft: the search field shows what the draft now holds.
    showDraftInField();
  }

  function reset(section: SettingsSection): void {
    if (section === 'import') invalidatePreview();
    const changes = resetSection(edits, section);
    if (carriedSettings) keptSettings = withoutSettings(carriedSettings, changes);
    // What a suggestion added goes too, so the next one chosen adds its own.
    if (field.searchSettings) field = { ...field, searchSettings: withoutSettings({ search: field.searchSettings }, changes).search ?? undefined };
    if (section === 'filtering' && draft.choice === 'song') {
      field = { ...field, expectedLength: undefined };
      draft = { ...draft, expectedLength: undefined };
    }
  }
  // Every section back to its defaults. Profiles are a choice of their own, and stay.
  let settingsResettable = $derived(sections.some(section => section.resettable));
  function resetSettings(): void {
    for (const { id } of sections) reset(id);
  }

  function choose(choice: NewJobChoice): void {
    if (preview.committing) return;
    pickerHeight = document.querySelector('.new-job-type-nav')?.closest<HTMLElement>('.modal-body')?.offsetHeight ?? pickerHeight;
    picking = false;
    void tick().then(() => composer?.querySelector<HTMLElement>('.new-job-config :is(input:not([type="file"]), textarea)')?.focus());
    // Back to the type it was: the job is as it was left.
    if (chosen && choice === draft.choice) return;
    chosen = true;
    upload?.abort();
    upload = null;
    uploading = false;
    fileName = '';
    optionsTab = null;
    const next = { ...draft, choice, artifactId: null, fileInput: 'upload' as const };
    next.artistId = null;
    if (choice === 'song' || choice === 'album' || choice === 'artist') {
      next.artist = '';
      next.title = '';
      next.album = '';
      next.expectedLength = undefined;
      field = searchField(next);
    } else {
      next.source = '';
      if (choice === 'spotify') next.spotifyInput = 'url';
    }
    change(next);
  }

  function invalidatePreview(): void {
    if (preview.committing) return;
    controller.stop();
    automaticStart = false;
    preview = { summary: null, loading: false, branches: new Map(), error: null };
    review.begin();
    error = null;
  }

  async function chooseFile(file: File): Promise<void> {
    if (preview.committing) return;
    change({ ...draft, artifactId: null });
    upload?.abort();
    const request = new AbortController();
    upload = request;
    fileName = file.name;
    uploading = true;
    try {
      const artifact = await daemonApi.uploadInputArtifact(file, request.signal);
      if (!request.signal.aborted) draft = { ...draft, artifactId: artifact.artifactId };
    } catch (cause) {
      if (!request.signal.aborted) error = cause instanceof Error ? cause : new Error(String(cause));
    } finally { if (upload === request) uploading = false; }
  }

  /** The job as a wishlist item. Built when it is saved, not when it was reviewed: the download
   *  options do not end a review, and what they hold by then is what the item stores. */
  function wishlistItem(job: Schema<'JobDraftDto'>): Schema<'WishlistItemRequestDto'> {
    const settings = editedSettings(ownSettings, edits);
    return { job: { ...job, downloadSettings: Object.keys(settings).length ? settings : null }, profileNames: [...profileNames] };
  }

  async function plan(start: boolean): Promise<void> {
    if (busy) return;
    preparing = true;
    try {
      // Flush the latest input and freeze editing before awaiting its settings.
      await tick();
      await settingsReady;
      if (stopped || settingsError || !valid) return;
      const settings = editedSettings(ownSettings, edits);
      error = null;
      const request = buildJobPreviewRequest(draft, { profileNames: [...profileNames], downloadSettings: settings });
      if (request.job.kind === 'Song' && conditionSession) {
        request.job.songQuery.length = searchExpectedLength(conditionSession.values.track.expectedLength) ?? null;
      }
      if (replaces) { await replaceJob(replaces, { job: request.job, profileNames: [...profileNames], downloadSettings: settings }); return; }
      if (target) {
        const item = wishlistItem(request.job);
        // Only a source has anything to review: what it lists, as the wishlist would read it.
        if (start || request.job.kind !== 'Extract') { await saveItem(item, asksNewOnly ? { newOnly } : {}); return; }
        reviewedJob = request.job;
        request.options = { profileNames: [...(wishlistSettings!.profileNames ?? []), ...profileNames],
          downloadSettings: mergeSettingsPatch(wishlistSettings!.downloadSettings ?? undefined, item.job.downloadSettings ?? {}) };
      }
      // A rebuilt source can contain different songs at the same positions.
      // Keep a shortlist unchecked until the user chooses from the new rows.
      // An item that is edited says itself which rows start out excluded.
      review.begin((!needsReview || review.untouched) && !(asksNewOnly && newOnly && !target?.itemId));
      reviewedDownloadOptions = sessions && { ...sessions.download.values };
      automaticStart = start && !target;
      void controller.create(request);
    } catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
    finally { preparing = false; }
  }

  // The job a review was made of. Its item excludes exactly what the review leaves unchosen.
  let reviewedJob: Schema<'JobDraftDto'> | null = null;
  async function saveItem(item: Schema<'WishlistItemRequestDto'>,
    save: { review?: Schema<'WishlistReviewDto'>; newOnly?: boolean } = {}): Promise<void> {
    saving = true;
    try {
      await (target!.itemId ? daemonApi.updateWishlistItem(target!.itemId, item, save)
        : daemonApi.addWishlistItem(target!.wishlist.wishlistId, item, save));
      onsaved?.();
    } finally { saving = false; }
  }

  async function replaceJob({ jobId, wrong }: NonNullable<NewJobStart['replaces']>, edited: Schema<'JobRerunDraftDto'>): Promise<void> {
    saving = true;
    try {
      const job = wrong ? (await daemonApi.markWrongDownload(jobId, { ...wrong, edited })).job! : await daemonApi.runEdited(jobId, edited);
      onreplaced?.(job);
    } finally { saving = false; }
  }

  async function saveReviewed(): Promise<void> {
    if (!reviewedJob || !preview.summary || review.awaitingExcluded) return;
    error = null;
    try {
      await saveItem(wishlistItem(reviewedJob),
        { review: { previewId: preview.summary.previewId, revision: preview.summary.revision, ...review.choice } });
    } catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
  }

  function startReviewed(): void {
    if (!sessions || !reviewedDownloadOptions) return;
    const changes = buildDownloadOptionsPatch(sessions.download.values, reviewedDownloadOptions, downloadCapabilities);
    const settings = changes.downloadSettings ?? {};
    if ('outputParentDir' in changes)
      settings.output = { ...settings.output, parentDir: changes.outputParentDir || sessions.download.defaults.outputParentDir };
    void controller.commit(review.choice.selection, review.choice.subtreeOverrides,
      Object.keys(settings).length ? settings : undefined);
  }

</script>

<Modal title={heading} heading={composerHeading} label={target ? heading : 'Automatic download'} closeLabel="Close automatic download" top flush={!picking} wide={!picking && Boolean(preview.summary)} locked={Boolean(preview.committing) || saving} {onclose}>
{#if picking}
  <JobTypeNav value={chosen ? draft.choice : null} onchange={choose} searchesOnly={searchOnly} />
{:else}
<section class="new-job-composer" aria-label={target ? heading : 'Automatic download'} bind:this={composer} style:min-height={pickerHeight ? `${pickerHeight}px` : undefined}>
  <div class="new-job-workspace" inert={preparing || preview.committing ? true : undefined}>
    <div class="new-job-layout" class:reviewing={Boolean(preview.summary)}>
      <div class="new-job-scroll-area">
        {#if draft.choice === 'artist' && !indexRelations}
          <p class="new-job-artist-note" data-testid="new-job-artist-off">Artists need the server to know every artist's releases. <SettingLink setting="index-relations">Turn on index-relations in Settings</SettingLink>.</p>
        {:else if draft.choice === 'artist' && !indexRelations?.ready}
          <!-- Turned on, and not here yet: the download shows, as the search bar shows that of its suggestions. -->
          <div class="new-job-artist-note" data-testid="new-job-artist-download">
            {#if indexRelations?.download}<IndexDownload download={indexRelations.download} subject="artists' releases" />
            {:else}<p>The artists' releases are not downloaded yet.</p>{/if}
          </div>
        {/if}
        <div class="new-job-config" class:unavailable={draft.choice === 'artist' && !indexRelations?.ready} inert={draft.choice === 'artist' && !indexRelations?.ready}>
          {#if draft.choice === 'artist' || draft.choice === 'song' || draft.choice === 'album'}
            <!-- Suggestions wait for typing: the dialog focuses the field as it opens, often with text already in it.
                 An artist has to be chosen from them, so until one is they also show whenever the field has the focus. -->
            <div class="new-job-search" oninput={() => (searchEngaged = true)}
              onfocusin={() => { if (draft.choice === 'artist' && !draft.artistId) searchEngaged = true; }}
              onfocusout={(event) => { if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) searchEngaged = false; }}>
              {#if draft.choice === 'artist'}
                <!-- The same field, naming an artist only. One is chosen from the suggestions: a name alone could be several artists. -->
                <SearchField id="new-job-search" floating artistOnly highlightFirst placeholder="Artist…" engaged={searchEngaged} compact
                  value={{ resultMode: 'album', mode: 'simple', query: draft.artist, artist: '', title: '' }}
                  searchCompletions={searchCompletions ?? { covers: false, index: 'full', ready: true }}
                  onchange={(next) => change({ ...draft, artist: next.query, artistId: next.query === draft.artist ? draft.artistId : null })}
                  onartist={(artist) => change({ ...draft, artist: artist.artist, artistId: artist.id ?? null })} ondownload={() => void plan(true)} />
              {:else}
                <!-- The search bar of the top of the page, without its mode picker: the type list beside it chooses. -->
                <SearchField id="new-job-search" floating value={field} placeholder={draft.choice === 'album' ? 'Album title…' : 'Song title…'}
                  {searchCompletions} engaged={searchEngaged} compact onchange={changeField} ondownload={() => void plan(true)} />
              {/if}
            </div>
            <!-- Beside the field, not in it: the suggestions open right under the field. -->
            {#if draft.choice === 'artist'}{@render artistReleasesChoice()}{/if}
          {:else}
            <JobInputs {draft} {fileName} onchange={change} onfile={(file) => void chooseFile(file)} />
            {#if artistSource}{@render artistReleasesChoice()}{/if}
          {/if}
          <section class="new-job-job-settings" aria-labelledby="new-job-settings-title">
            <div class="new-job-settings-heading">
              <h3 id="new-job-settings-title" class="new-job-settings-title">Settings</h3>
              <div class="new-job-settings-actions quiet-buttons">
                {#if settingsResettable}<button class="button small" type="button" data-testid="new-job-settings-reset" disabled={!sessions || Boolean(settingsError)} onclick={resetSettings}>Reset</button>{/if}
                <ProfilePicker value={profileNames} applied={appliedProfiles} disabled={Boolean(preview.committing)} onchange={selectProfiles} quiet />
              </div>
            </div>
            <SettingsRows id="new-job-options" testId="new-job" {sections} bind:open={optionsTab} disabled={!sessions || Boolean(settingsError)}
              onreset={reset} onclear={(section) => clearSection(edits, section)}>
              {#snippet panel(section)}
              {#if settingsLoading && !sessions}<LoadingIndicator label="Loading effective settings" />
              {:else if settingsError}<p role="alert">{settingsError.message}</p><button type="button" data-testid="new-job-settings-retry" onclick={() => settingsRetry++}>Retry settings</button>
              {:else if section === 'import' && sessions}
                <div class="config-sections">
                  <ImportOptionsPanel value={sessions.imports.values} upgrade={!artistSource} onchange={(value) => { invalidatePreview(); sessions!.imports.values = value; }} />
                  {#if draft.choice === 'csv'}
                    <CsvMapping value={sessions.csv.values} onchange={(value) => { invalidatePreview(); sessions!.csv.values = value; }} />
                  {/if}
                </div>
              {:else if (section === 'filtering' || section === 'ranking') && conditionSession}
                <SearchConfigPanel showActions={false} mode={family === 'album' ? 'album' : 'track'} configurationFamily={family}
                  bind:conditions={conditionSession.values} loadDefaults={() => conditionSession!.defaults}
                  section={section === 'filtering' ? 'conditions' : 'ranking'} embedded automatic singleItem={family !== 'mixed'} />
              {:else if section === 'download' && sessions}
                <DownloadOptionsPanel bind:value={sessions.download.values} capabilities={downloadCapabilities} />
              {/if}
              {/snippet}
            </SettingsRows>
          </section>
        </div>
        {#if error || preview.error || preview.summary?.state === 'Expired'}<p class="mutation-status rejected" role="alert">{(error ?? preview.error)?.message ?? 'This preview has expired. Review it again before starting.'}</p>{/if}
        {#if uploading}<p role="status">Uploading source file…</p>{/if}
        {#if replaces && (target || replaces.wrong)}<p class="new-job-replace-note" data-testid="new-job-replace-note">{target ? 'Saving searches for this item again' : 'This replaces the wrong download'}{!replaces.wrong ? '.' : replaces.wrong.deleteFiles ? ', and deletes the files of the wrong download.' : '. Its files are kept.'}{target ? '' : ' These options apply to this download only.'}</p>{/if}
      </div>
      {#if preview.summary}
        <!-- What the job would start, beside what it was made from. -->
        <aside class="new-job-review" aria-label="Review">
          <header class="new-job-settings-heading">
            <h3 class="new-job-settings-title">Review</h3>
            <div class="new-job-settings-actions quiet-buttons">
              <button class="button small" type="button" data-testid="new-job-selection-toggle" disabled={review.awaitingExcluded} onclick={() => { review.toggleAll(); reviewChanged(); }}>{review.all ? 'Deselect all' : 'Select all'}</button>
            </div>
          </header>
          <section class="new-job-preview" use:keyboardList={{
            scope: preview.summary.previewId, revision: preview.branches, contained: true,
            beginRange: review.awaitingExcluded || preview.committing ? undefined : beginReviewRange,
            loadPage: key => void controller.loadBranch(key === 'root' ? null : key),
          }}>
            {@render branch(null, 0)}
          </section>
        </aside>
      {/if}
    </div>
      <footer class="new-job-footer">
        {#if target && preview.summary}
          {@const left = Number(preview.summary.selectableNodeCount) - review.selectedCount}
          {@const later = artistSource ? 'new releases' : 'new additions'}
          <!-- Counts of a review still planning, failed or without the item's exclusions say nothing yet. -->
          <div class="new-job-footer-status">
            {@render newOnlyChoice()}
            <span data-testid="wishlist-review-status">{!previewReady || review.awaitingExcluded ? ''
              : review.selectedCount ? `${review.selectedCount} wanted${left > 0 ? ` · ${left} excluded` : ''}${asksNewOnly ? '' : ` · ${later} are added`}`
              : asksNewOnly ? '' : artistSource ? 'New releases only' : 'New additions only'}</span>
          </div>
          <div class="new-job-footer-actions">
            <button type="button" class="button" disabled={!valid || busy} onclick={() => plan(false)}>Review again</button>
            <button type="button" class="button primary" data-testid="wishlist-item-save" aria-keyshortcuts="Control+Enter" disabled={!committable || busy || review.awaitingExcluded} onclick={() => void saveReviewed()}><span>{target.itemId ? 'Save' : 'Add to wishlist'}</span><kbd class="button-shortcut" aria-hidden="true">Ctrl+Enter</kbd></button>
          </div>
        {:else if target}
          <div class="new-job-footer-status">{@render newOnlyChoice()}<span role="status">{preview.loading ? 'Planning…' : ''}</span></div>
          <div class="new-job-footer-actions">
            {#if draft.choice !== 'song' && draft.choice !== 'album'}<button type="button" class="button" data-testid="wishlist-item-review" disabled={!valid || busy} onclick={() => plan(false)}>Review</button>{/if}
            <button type="button" class="button primary" data-testid="wishlist-item-save" aria-keyshortcuts="Control+Enter" disabled={!valid || busy} onclick={() => plan(true)}><span>{target.itemId ? 'Save' : 'Add to wishlist'}</span><kbd class="button-shortcut" aria-hidden="true">Ctrl+Enter</kbd></button>
          </div>
        {:else if preview.summary}
          <span class="new-job-footer-status">{review.selectedCount} selected</span>
          <div class="new-job-footer-actions">
            <button type="button" class="button" disabled={!valid || busy} onclick={() => plan(false)}>Review again</button>
            <button type="button" class="button primary" aria-keyshortcuts="Control+Enter" disabled={!committable || !review.selectedCount || busy} data-testid="new-job-start" onclick={startReviewed}><span>{preview.committing ? 'Starting…' : `Start ${review.selectedCount} ${review.selectedCount === 1 ? 'job' : 'jobs'}`}</span><kbd class="button-shortcut" aria-hidden="true">Ctrl+Enter</kbd></button>
          </div>
        {:else}
          <span class="new-job-footer-status" role="status">{preview.loading ? 'Planning…' : ''}</span>
          <div class="new-job-footer-actions">
            {#if !replaces}<button type="button" class="button" data-testid="new-job-review" disabled={!valid || busy} onclick={() => plan(false)}>Review</button>{/if}
            <button type="button" class="button primary" aria-keyshortcuts="Control+Enter" disabled={!valid || busy} data-testid="new-job-start" onclick={() => plan(true)}><span>Start</span><kbd class="button-shortcut" aria-hidden="true">Ctrl+Enter</kbd></button>
          </div>
        {/if}
      </footer>
  </div>
</section>
{/if}
</Modal>

{#snippet composerHeading()}
  <span class="new-job-heading">
    {#if !picking && !replaces && !target?.listed}<button type="button" class="button quiet new-job-back" data-testid="new-job-back" aria-label="Choose another type" disabled={preparing || Boolean(preview.committing) || saving} onclick={() => (picking = true)}><Icon name="arrow-left" /></button>{/if}
    <span>{heading}</span>
    {#if !picking}<span class="badge new-job-type-badge" data-testid="new-job-type">{choiceMetadata.label}</span>
          <!-- What the input needs, with the manual's section for it. -->
          {#if draft.choice === 'csv'}
            <HelpPopover title="CSV file" testId="csv-input-help">A row with a track title is a song; a row without one is an album. Only a title or album column is needed, and columns with common names are found automatically. <ManualLink topic="csvInput">CSV files</ManualLink></HelpPopover>
          {:else if draft.choice === 'list'}
            <HelpPopover title="List file" testId="list-input-help">One input per line: a search string, a URL or the path of another file. Conditions for that line can follow it, separated by at least two spaces or a tab. <ManualLink topic="listInput">List files</ManualLink></HelpPopover>
          {:else if draft.choice === 'spotify'}
            <HelpPopover title="Spotify input" testId="spotify-input-help"><span>Uses the <SettingLink section="spotify-id">Spotify app set in Settings</SettingLink>. Playlists and liked music also need a one-time login, and playlists must be your own or ones you collaborate on.</span> <ManualLink topic="spotifyInput">Setting up Spotify</ManualLink></HelpPopover>
          {:else if draft.choice === 'soundcloud'}
            <HelpPopover title="SoundCloud input" testId="soundcloud-input-help"><span>SoundCloud needs an <SettingLink setting="soundcloud-token">OAuth token</SettingLink>, also for public items.</span> <ManualLink topic="soundcloudInput">Setting up SoundCloud</ManualLink></HelpPopover>
          {/if}
    {/if}
  </span>
{/snippet}

{#snippet artistReleasesChoice()}
  <div class="new-job-source-mode new-job-artist-releases">
    <div class="segmented-control new-job-segmented" role="group" aria-label="What to download of the artist">
      {#each [['releases', 'Releases'], ['songs', 'Songs']] as [mode, label] (mode)}
        {@const active = Boolean(artistReleases?.songs) === (mode === 'songs')}
        <button type="button" data-testid={`artist-${mode}`} aria-pressed={active} class:active disabled={!artistReleases}
          onclick={() => chooseArtistReleases({ ...artistReleases!, songs: mode === 'songs' })}>{label}</button>
      {/each}
    </div>
    {#if artistReleases && !artistReleases.songs}
      <MenuButton label="Release types" text={releaseTypesLabel(artistReleases)} icon="chevron-down" align="start" class="button new-job-release-types" testId="artist-release-types">
        {#snippet children()}
          {#each [releaseFormats, releaseKinds] as types}
            {#each types as [type, label] (type)}
              {@const chosen = artistReleases.types.includes(type)}
              {@render releaseLine(`release-type-${type.toLowerCase()}`, label, chosen, () => chooseArtistReleases(withReleaseType(artistReleases, type, !chosen)), isLastFormat(artistReleases, type))}
            {/each}
            <div class="menu-separator" role="separator"></div>
          {/each}
          {@render releaseLine('artist-appearances', 'Appearances', artistReleases.appearances, () => chooseArtistReleases({ ...artistReleases, appearances: !artistReleases.appearances }),
            false, 'Releases of other artists with a song of theirs found on none of their own')}
        {/snippet}
      </MenuButton>
    {/if}
  </div>
{/snippet}

{#snippet newOnlyChoice()}
  {#if asksNewOnly}<label class="config-check"><input type="checkbox" data-testid="artist-new-only" checked={newOnly}
    onchange={(event) => { invalidatePreview(); newOnly = event.currentTarget.checked; }} /> New releases only</label>{/if}
{/snippet}

{#snippet releaseLine(testId: string, label: string, checked: boolean, toggle: () => void, disabled = false, title?: string)}
  <button type="button" class="menu-item" role="menuitemcheckbox" aria-checked={checked} data-testid={testId} {disabled} {title} onclick={toggle}>
    <span class="menu-check"><Icon name="check" /></span><span>{label}</span></button>
{/snippet}

{#snippet branch(parent: string | null, depth: number)}
  {@const page = preview.branches.get(parent)}
  <div class:job-preview-tree={depth === 0}>
    {#each page?.items ?? [] as node (node.ref)}
      {@const count = review.counts.get(node.ref) ?? 0}
      {@const selected = review.selectedUnder(node.ref)}
      <!-- An import that read one list is that list: one row, named by what it read, holds the list's jobs. -->
      {@const read = soleList(node)}
      {@const shown = read ?? node}
      {@const mark = kindMark(node.kind, node.sourceArtist || Boolean(read?.sourceArtist))}
      <div class="job-preview-node" style={`--job-preview-depth:${depth}`}>
        <label class="job-preview-row" data-keyboard-item={node.ref} data-range-disabled={!count || undefined} tabindex="-1">
          <input type="checkbox" disabled={!count || review.awaitingExcluded} checked={selected === count && count > 0} indeterminate={selected > 0 && selected < count} onchange={(event) => { if (!preview.committing) { review.toggle(node.ref, event.currentTarget.checked); reviewChanged(); } }} />
          <span class="file-type-mark job-kind-mark" data-kind={mark?.tone} role="img" aria-label={previewNodeType(node)} title={previewNodeType(node)}>{mark?.word}</span>
          <span class="job-preview-name">
            <strong class="job-preview-title" title={previewNodeTitle(shown)}>{previewNodeTitle(shown)}</strong>
            {#if (node.kind === 'Song' || node.kind === 'Album') && node.queryText != null}
              <small>{node.queryText ? `Searches for ${node.queryText}` : 'Search text is empty after cleanup'}</small>
            {/if}
            {#if node.failureMessage}<small class="job-preview-error">{node.failureMessage}</small>{/if}
          </span>
          <span class="job-preview-details">
            <!-- The mark says what a job is; an import also says what it reads. -->
            {#if node.kind === 'Extract'}<span>{previewNodeType(node)}</span>{/if}
            {#if node.kind === 'Extract' && Number(shown.directChildCount) > 0}<span>·</span>{/if}
            {#if Number(shown.directChildCount) > 0}<span>{count} {count === 1 ? 'job' : 'jobs'}</span>{/if}
          </span>
        </label>
        {#if Number(shown.directChildCount) > 0}
          <div class="job-preview-children">{@render branch(shown.ref, depth + 1)}</div>
        {/if}
      </div>
    {/each}
    {#if !needsReview}
      {#if page?.error}<p role="alert">{page.error.message}</p>{/if}
      {#if !page || page.nextCursor || page.error || page.loading}
        <div data-keyboard-page={parent ?? 'root'} data-loading={Boolean(page?.loading)} data-failed={Boolean(page?.error)}>
          <LoadMoreButton label={page?.error ? 'Retry' : 'Load more'} loading={page?.loading} disabled={preview.summary?.state === 'Planning'} onclick={() => void controller.loadBranch(parent)} />
        </div>
      {/if}
    {/if}
  </div>
{/snippet}
