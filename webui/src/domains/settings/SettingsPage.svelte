<script lang="ts">
  import { onDestroy, tick, untrack } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { DaemonApiError, DaemonHttpClient } from '../../api/http';
  import type { Schema } from '../../api/types';
  import EmptyState from '../../components/EmptyState.svelte';
  import Icon from '../../components/Icon.svelte';
  import SettingLink, { type SettingTarget } from '../../components/SettingLink.svelte';
  import Notice from '../../components/Notice.svelte';
  import { browserSession } from '../../api/session.svelte';
  import ConfigurationNotices from '../system/ConfigurationNotices.svelte';
  import { refreshPageSettings } from '../../lib/page-settings.svelte';
  import ManualLink, { type manualPages } from '../../components/ManualLink.svelte';
  import ResultFilterControl from '../../components/ResultFilterControl.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import ApiKeys from './ApiKeys.svelte';
  import ShortcutsReference from './ShortcutsReference.svelte';

  type Setting = Schema<'SettingDto'>;
  type Change = { text?: string; items?: string[]; unset?: boolean };

  let { daemon, workActive, category, focus, oncategorychange }: {
    daemon: Schema<'DaemonStateDto'> | null;
    workActive: boolean;
    // The category being browsed. It is part of the address; choosing one replaces it rather than adding history.
    category: string | null;
    // A setting or section to show, from a link elsewhere in the app. Its category becomes the address, which clears it.
    focus: SettingTarget | null;
    oncategorychange: (slug: string) => void;
  } = $props();
  // The daemon's revision changes whenever its configuration does, from any source.
  const revision = $derived(daemon?.configuration?.revision ?? 0);
  // Whether stored changes are waiting for a restart.
  const restartPending = $derived(daemon?.configuration?.restartRequired ?? false);
  const http = new DaemonHttpClient();
  let settings = $state<Schema<'DaemonSettingsDto'> | null>(null);
  let query = $state('');
  // The category picked among search results; clearing a search returns to the one being browsed.
  let resultCategory = $state<string | null>(null);
  let modifiedOnly = $state(false);
  let loadError = $state<string | null>(null);
  let disabled = $state(false);
  let errors = $state<Record<string, string>>({});
  const pending = new SvelteSet<string>();

  // One request at a time. A revision that changes meanwhile is fetched after it,
  // unless the answer already has that revision.
  const abort = new AbortController();
  let loading = false;
  function load(): void {
    if (loading || settings?.revision === revision) return;
    loading = true;
    const requested = revision;
    http.get<Schema<'DaemonSettingsDto'>>('/settings', abort.signal)
      .then(result => { settings = result; loadError = null; disabled = false; })
      .catch(cause => {
        if (abort.signal.aborted) return;
        disabled = cause instanceof DaemonApiError && (cause.code === 'settings-disabled' || cause.code === 'settings-unavailable');
        loadError = message(cause);
      })
      .finally(() => {
        loading = false;
        if (!abort.signal.aborted && revision !== requested) load();
      });
  }
  $effect(() => {
    void revision;
    untrack(load);
  });
  onDestroy(() => abort.abort());

  $effect(() => {
    const target = focus;
    const name = target && ('setting' in target ? target.setting : target.section);
    const setting = name ? settings?.settings.find(other => other.name === name) : undefined;
    if (!target || !setting) return;
    query = '';
    modifiedOnly = false;
    oncategorychange(slug(setting.group));
    void tick().then(() => {
      const row = document.querySelector<HTMLElement>(`[data-setting="${CSS.escape(setting.name)}"]`);
      if ('section' in target) { row?.closest('section')?.scrollIntoView({ block: 'start' }); return; }
      row?.scrollIntoView({ block: 'center' });
      row?.classList.remove('config-highlight');
      void row?.offsetWidth;
      row?.classList.add('config-highlight');
    });
  });

  const modified = (setting: Setting) => !!setting.stored || (setting.secret && setting.source === 'stored');
  // The server skips by its own record of downloads, so the settings of a list's index file are left out.
  // Lists still write and read that file; the configuration file sets these, and one shows here only while
  // a value is stored.
  const indexFileSettings = new Set(['write-index', 'index-path', 'skip-not-found']);
  const listed = (setting: Setting) => !indexFileSettings.has(setting.name) || modified(setting);
  const modifiedCount = $derived(settings?.settings.filter(modified).length ?? 0);
  // Resetting the last changed setting leaves nothing to filter to: show everything again.
  const onlyModified = $derived(modifiedOnly && modifiedCount > 0);
  const slug = (group: string) => group.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  function choose(group: string | null): void {
    if (filtering) resultCategory = group === null ? null : slug(group);
    else if (group !== null) oncategorychange(slug(group));
  }
  function search(value: string): void {
    query = value;
    resultCategory = null;
  }
  // Matches by category, in the daemon's order. Searching looks through every category.
  const matches = $derived.by(() => {
    const words = query.toLowerCase().split(/\s+/).filter(Boolean);
    const result = new Map<string, Setting[]>();
    for (const setting of settings?.settings.filter(listed) ?? []) {
      if (!result.has(setting.group)) result.set(setting.group, []);
      if (onlyModified && !modified(setting)) continue;
      const text = `${setting.name} ${title(setting)} ${setting.group} ${setting.section} ${setting.description}`.toLowerCase();
      if (words.every(word => text.includes(word))) result.get(setting.group)!.push(setting);
    }
    return result;
  });
  const filtering = $derived(query.trim() !== '' || onlyModified);
  // Listed after the categories, though the daemon has no settings for them.
  const extras = [{ id: 'api-keys', label: 'API keys' }, { id: 'keyboard-shortcuts', label: 'Keyboard shortcuts' }] as const;
  const extra = $derived(filtering ? undefined : extras.find(entry => entry.id === category)?.id);
  const selected = $derived(filtering
    ? [...matches.keys()].find(group => slug(group) === resultCategory) ?? null
    : extra ? null
    : [...matches.keys()].find(group => slug(group) === category) ?? [...matches.keys()][0] ?? null);
  // Phones list the categories in one scrolling row; keep the open one in sight.
  let categories = $state<HTMLElement>();
  $effect(() => {
    void [categories, selected, extra];
    // A link can change the category in this same update, before the list shows it.
    void tick().then(() => {
      const open = categories?.querySelector<HTMLElement>('.active');
      if (categories && open)
        categories.scrollLeft = open.offsetLeft - categories.offsetLeft - (categories.clientWidth - open.offsetWidth) / 2;
    });
  });
  // One card per section of each visible category.
  const shown = $derived([...matches].filter(([group, entries]) => entries.length && (selected === null || group === selected))
    .flatMap(([, entries]) => [...new Set(entries.map(setting => setting.section))]
      .map(section => [section, entries.filter(setting => setting.section === section)] as const)));

  const words: Record<string, string> = {
    pref: 'prefer', ip: 'IP', ui: 'UI', kib: 'KiB', dir: 'directory', tol: 'tolerance', cond: 'conditions', url: 'URL', api: 'API',
    str: 'string', ft: 'feat.', yt: 'yt', dlp: 'dlp',
  };
  function title(setting: Setting): string {
    // A card of preferred conditions already says what pref- would.
    // Likewise the interface's own category, whose settings all start with web-.
    const name = setting.section === 'Preferred' ? setting.name.replace(/^pref-/, '')
      : setting.group === 'Interface' ? setting.name.replace(/^web-/, '') : setting.name;
    const text = name === 'yt-dlp' || name.startsWith('yt-dlp-') ? name.replace('yt-dlp', 'yt‑dlp').replaceAll('-', ' ')
      : name.split('-').map(word => words[word] ?? word).join(' ');
    return text.charAt(0).toUpperCase() + text.slice(1);
  }
  // Descriptions are shared with the command line and spell other settings as flags. Here those
  // become links to the setting; flags that only exist on the command line stay as written.
  const names = $derived(new Set(settings?.settings.map(setting => setting.name)));
  function describe(text: string): { text: string; setting?: string }[] {
    return text.split(/(--[a-z][a-z0-9-]*)/).filter(Boolean)
      .map(part => names.has(part.slice(2)) && part.startsWith('--') ? { text: part.slice(2), setting: part.slice(2) } : { text: part });
  }
  // Manual pages for what a description cannot explain in a line.
  type ManualTopic = keyof typeof manualPages;
  const settingManual: Record<string, ManualTopic> = {
    'name-format': 'nameFormat', 'on-complete': 'onComplete',
    'searches-per-time': 'rateLimits', 'searches-renew-time': 'rateLimits',
    listen: 'connectivity', 'listen-port': 'connectivity',
  };
  const sectionManual: Record<string, ManualTopic> = {
    'Sharing and Uploads': 'sharing', Required: 'rankingAndFiltering', Preferred: 'rankingAndFiltering',
    Spotify: 'spotifyInput', YouTube: 'youtubeKey', SoundCloud: 'soundcloudInput', Lidarr: 'lidarr',
  };

  let signOutPending = $state(false);
  let signOutError = $state<string | null>(null);
  async function signOut(): Promise<void> {
    signOutPending = true;
    signOutError = null;
    try { await browserSession.logout(); }
    catch (cause) { signOutError = message(cause); }
    finally { signOutPending = false; }
  }

  function message(cause: unknown): string { return cause instanceof Error ? cause.message : 'Request failed.'; }

  // Changes that delete what the old value kept. The row asks before storing one.
  type Loss = { message: string; action: string };
  const days = (value: string) => value.toLowerCase() === 'forever' ? Infinity : value.trim() === '' ? NaN : Number(value);
  const current = (name: string) => settings?.settings.find(other => other.name === name)?.value?.text ?? '';
  function loss(setting: Setting, next: string): Loss | null {
    const old = text(setting);
    if (setting.name === 'web-search-completions')
      return old === 'true' && next !== 'true' && current('web-search-completion-index') && current('index-relations') !== 'true'
        ? { message: 'This deletes the downloaded suggestion index.', action: 'Turn off and delete' } : null;
    if (setting.name === 'web-search-completion-index') {
      // The relations keep the full index whatever is chosen here.
      if (current('web-search-completions') !== 'true' || current('index-relations') === 'true' || !old || next === old) return null;
      if (!next) return { message: 'This deletes the downloaded suggestion index.', action: 'Reset and delete' };
      return old === 'full'
        ? { message: 'This deletes the rarely played music from the downloaded suggestion index.', action: 'Change and delete' } : null;
    }
    if (setting.name === 'index-relations') {
      if (old !== 'true' || next === 'true') return null;
      const suggesting = current('web-search-completions') === 'true';
      return { message: suggesting && current('web-search-completion-index') === 'full' ? 'This deletes the downloaded relations.'
        : suggesting && current('web-search-completion-index') ? 'This deletes the downloaded relations and the rarely played music from the suggestion index.'
        : 'This deletes the downloaded relations and index.', action: 'Turn off and delete' };
    }
    if (setting.name === 'retention')
      return old !== 'true' && next === 'true' && settings!.settings.some(other => other.name.endsWith('-retention-days') && days(text(other)) < Infinity)
        ? { message: 'After the next restart, history older than the retention periods is deleted permanently.', action: 'Turn on' } : null;
    if (setting.name.endsWith('-retention-days') && current('retention') === 'true' && days(next) < days(old)) {
      const what = `${setting.name.slice(0, -'-retention-days'.length).replaceAll('-', ' ')}s`;
      return { message: `After the next restart, ${what} older than ${days(next)} ${days(next) === 1 ? 'day' : 'days'} are deleted permanently.`, action: 'Shorten' };
    }
    return null;
  }
  let asking = $state<Loss & { name: string; answer: (confirmed: boolean) => void } | null>(null);
  function answer(confirmed: boolean): void {
    const question = asking;
    asking = null;
    question?.answer(confirmed);
  }

  async function store(setting: Setting, change: Change): Promise<boolean> {
    answer(false);
    const lost = change.items ? null : loss(setting, change.unset ? underneath(setting)?.text ?? '' : change.text ?? '');
    if (lost && !await new Promise<boolean>(resolve => { asking = { ...lost, name: setting.name, answer: resolve }; })) {
      delete errors[setting.name];
      return false;
    }
    pending.add(setting.name);
    try {
      settings = await http.patch<Schema<'DaemonSettingsDto'>>('/settings', { changes: [{ name: setting.name, ...change }] });
      delete errors[setting.name];
      // Settings served in the page itself, such as the theme, apply without a reload.
      void refreshPageSettings().catch(() => {});
      return true;
    } catch (cause) { errors[setting.name] = message(cause); return false; }
    finally { pending.delete(setting.name); }
  }

  const text = (setting: Setting) => setting.value?.text ?? '';
  const items = (setting: Setting) => setting.value?.items ?? [];
  const isOn = (setting: Setting) => text(setting) === 'true';
  const long = (setting: Setting) => setting.type === 'list' || (setting.type === 'string' && !setting.choices);
  const canToggle = (setting: Setting) => setting.type === 'bool' && !setting.locked && !pending.has(setting.name);
  function toggle(setting: Setting): void {
    if (canToggle(setting)) void store(setting, { text: isOn(setting) ? 'false' : 'true' });
  }
  // What the setting falls back to without a value stored here.
  function underneath(setting: Setting): Schema<'SettingValueDto'> | null | undefined {
    return setting.configured ?? setting.default;
  }
  async function storeText(setting: Setting, field: HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement): Promise<void> {
    const value = field.value;
    // Emptying a field resets it. Only where that would bring a value back
    // (a configured or default text) is empty stored as the value itself.
    const reset = value === '' && (setting.type !== 'string' || setting.secret || !underneath(setting)?.text);
    let stored = true;
    if (reset) { if (modified(setting)) stored = await store(setting, { unset: true }); }
    else if (value !== text(setting) || setting.secret) stored = await store(setting, { text: value });
    // Back to the value in effect: the error was about a value that is gone.
    else delete errors[setting.name];
    // Show the value in effect, as the daemon spells it ("2" for "02"; never a typed secret).
    // A rejected value stays for correcting; a declined one does not.
    if (stored || !errors[setting.name]) field.value = setting.secret ? '' : text(settings?.settings.find(other => other.name === setting.name) ?? setting);
  }
  function storeItems(setting: Setting, next: string[]): void {
    if (!next.length && !underneath(setting)?.items?.length) void store(setting, { unset: true });
    else void store(setting, { items: next });
  }
  function addItem(setting: Setting, input: HTMLInputElement): void {
    const item = input.value.trim();
    if (!item) return;
    input.value = '';
    storeItems(setting, [...items(setting), item]);
  }
  function commitOnEnter(event: KeyboardEvent): void {
    if (event.key === 'Enter') (event.currentTarget as HTMLElement).blur();
  }
  function readable(setting: Setting): string {
    if (setting.secret) return setting.source === 'default' ? 'Not set' : 'Set';
    if (setting.type === 'bool') return isOn(setting) ? 'On' : 'Off';
    return setting.value?.items?.join(', ') || text(setting) || '—';
  }

  const lockReasons: Record<string, string> = {
    operator: 'Set in the config file or on the command line.',
    'command-line': 'Set on the daemon command line.',
    configured: 'Set in the config file.',
  };
  // Why a setting is locked is on its lock; only a change that has no effect earns a line.
  function note(setting: Setting): string | null {
    if (setting.locked && setting.stored) return `The value changed here is not in effect. ${lockReasons[setting.locked]}`;
    if (setting.name === 'web-search-completion-index' && text(setting) !== 'full'
      && current('index-relations') === 'true' && current('web-search-completions') === 'true')
      return 'Suggestions use the full index while --index-relations is on.';
    return null;
  }
  function configured(setting: Setting): string | null {
    if (setting.secret || !setting.configured) return null;
    return (setting.configured.items?.join(', ') ?? setting.configured.text) || 'empty';
  }
</script>

{#snippet described(text: string)}{#each describe(text) as part, index (index)}{#if part.setting}<SettingLink setting={part.setting}><code>{part.text}</code></SettingLink>{:else}{part.text}{/if}{/each}{/snippet}

<section class="page settings-page">
<header class="page-heading"><div class="page-heading-title"><h1>Settings</h1></div></header>
{#if signOutError}<Notice variant="unavailable" ondismiss={() => signOutError = null}>{signOutError}</Notice>{/if}
<ConfigurationNotices {daemon} {workActive} />
{#if !settings && !loadError}<LoadingIndicator />
{:else}
<div class="settings-layout">
  <div class="settings-side">
    {#if settings}<ResultFilterControl bind:value={() => query, search} placeholder="Search settings…" ariaLabel="Search settings" />{/if}
    <nav bind:this={categories} aria-label="Setting categories">
      {#if filtering}
        <button class="choice" class:active={selected === null} type="button" onclick={() => choose(null)}>
          <span>All results</span><small>{[...matches.values()].reduce((sum, entries) => sum + entries.length, 0)}</small>
        </button>
      {/if}
      {#each matches as [group, entries] (group)}
        {#if entries.length || !filtering}
          <button class="choice" class:active={selected === group} type="button" data-category={group} onclick={() => choose(group)}>
            <span>{group}</span>{#if filtering}<small>{entries.length}</small>{/if}
          </button>
        {/if}
      {/each}
      {#if !filtering}
        {#if matches.size}<div class="settings-separator" role="separator"></div>{/if}
        {#each extras as { id, label } (id)}
          <button class="choice" class:active={extra === id} type="button" data-category={id} onclick={() => oncategorychange(id)}><span>{label}</span></button>
        {/each}
        {#if browserSession.data?.authenticationEnabled}
          <button class="choice settings-sign-out" type="button" onclick={() => void signOut()} disabled={signOutPending}><span>Sign out</span><Icon name="log-out" /></button>
        {/if}
      {/if}
    </nav>
    {#if modifiedCount}
      <div class="settings-modified">
        <button class="choice" class:active={onlyModified} id="settings-modified-only" type="button" aria-pressed={onlyModified}
          onclick={() => { modifiedOnly = !onlyModified; resultCategory = null; }}><span>Changed here</span><small>{modifiedCount}</small></button>
      </div>
    {/if}
    {#if settings?.policy === 'prefer-config'}<p class="settings-policy">The config file takes precedence over changes made here.</p>{/if}
  </div>

  <div class="settings-list">
    {#if extra === 'api-keys'}<ApiKeys />
    {:else if extra}<ShortcutsReference />
    {:else if disabled}<EmptyState title="Settings are managed in the config file" detail="To change them here, set web-settings-policy in the config file." />
    {:else if loadError}<p class="setting-error" role="alert">{loadError}</p>
    {:else if !shown.length}<p class="settings-empty">No settings match.</p>{/if}
    {#each extra || loadError ? [] : shown as [section, entries] (`${entries[0]?.group}/${section}`)}
      <section class="panel dim" aria-label={section}>
        <h2>{section}{#if sectionManual[section]}<ManualLink topic={sectionManual[section]} class="help-button" label={`${section} in the manual`}><Icon name="help" /></ManualLink>{/if}</h2>
        <ul class="setting-rows">
          {#each entries as setting (setting.name)}
            {@const id = `setting-${setting.name}`}
            {@const busy = pending.has(setting.name)}
            {@const toggles = setting.type === 'bool' && !setting.locked}
            {@const manual = settingManual[setting.name]}
            <!-- The switch is the keyboard control; the row is a larger target for the pointer. -->
            <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
            <li data-setting={setting.name} class:modified={modified(setting) && !setting.locked} class:long={long(setting) && !setting.locked}
              class:toggles onclick={event => {
                // Labels, links and controls already act on their own.
                if (!(event.target as Element).closest('button, a, input, select, textarea, label')) toggle(setting);
              }}>
              <div class="setting-about">
                <div class="setting-title">
                  <label for={id}>{title(setting)}</label>
                  {#if manual}<ManualLink topic={manual} class="help-button" label={`${title(setting)} in the manual`}><Icon name="help" /></ManualLink>{/if}
                  <code>{setting.name}</code>
                  {#if !setting.locked}
                    {#if !modified(setting)}
                      {#if setting.source === 'file'}<small>config file</small>{/if}
                    {:else}
                      {#if configured(setting) !== null}<small class="setting-configured" title={configured(setting)}>config file: {configured(setting)}</small>{/if}
                      {#if setting.restartRequired && restartPending}<small>applies after restart</small>{/if}
                    {/if}
                  {/if}
                  {#if modified(setting)}
                    <button class="text-link" type="button" data-action="reset" disabled={busy} onclick={() => void store(setting, { unset: true })}>Reset</button>
                  {/if}
                </div>
                <p>{@render described(setting.description)}</p>
                {#if note(setting)}<p class="setting-note">{@render described(note(setting)!)}</p>{/if}
                {#if errors[setting.name]}<p class="setting-error" role="alert">{errors[setting.name]}</p>{/if}
              </div>
              <div class="setting-control">
                {#if setting.locked}
                  <span class="setting-readonly" {id} title={lockReasons[setting.locked]}>
                    <span class="setting-lock" role="img" aria-label={lockReasons[setting.locked]}><Icon name="lock" /></span><span class="setting-path"><bdi dir="ltr">{readable(setting)}</bdi></span></span>
                {:else if setting.type === 'bool'}
                  <button class="choice setting-switch" {id} type="button" role="switch" aria-label={title(setting)} aria-checked={isOn(setting)}
                    disabled={busy} onclick={() => toggle(setting)}>
                    <span class="switch large" class:on={isOn(setting)} aria-hidden="true"></span>
                  </button>
                {:else if setting.type === 'list'}
                  <div class="field-group setting-items">
                    {#each items(setting) as item, index (index)}
                      <div class="setting-item">
                        <span class="setting-path" title={item}><bdi dir="ltr">{item}</bdi></span>
                        <button class="button quiet" type="button" aria-label={`Remove ${item}`} disabled={busy}
                          onclick={() => storeItems(setting, items(setting).filter((_, other) => other !== index))}><Icon name="x" /></button>
                      </div>
                    {/each}
                    <input {id} placeholder={items(setting).length ? 'Add another…' : 'Add…'} autocomplete="off" spellcheck="false" disabled={busy}
                      onkeydown={event => { if (event.key === 'Enter') addItem(setting, event.currentTarget); }}
                      onblur={event => addItem(setting, event.currentTarget)} />
                  </div>
                {:else if setting.choices}
                  <select class="field" {id} disabled={busy} value={text(setting)} onchange={event => void storeText(setting, event.currentTarget)}>
                    {#if !setting.choices.includes(text(setting))}<option value={text(setting)}>{text(setting)}</option>{/if}
                    {#each setting.choices as choice (choice)}<option value={choice}>{choice}</option>{/each}
                  </select>
                {:else if text(setting).includes('\n') || setting.name === 'user-description'}
                  <textarea class="field" {id} rows="4" disabled={busy} value={text(setting)}
                    onchange={event => void storeText(setting, event.currentTarget)}></textarea>
                {:else}
                  <input class="field" {id} disabled={busy} autocomplete="off" spellcheck="false"
                    type={setting.secret ? 'password' : 'text'} inputmode={setting.type === 'int' ? 'numeric' : setting.type === 'number' ? 'decimal' : undefined}
                    placeholder={setting.secret ? (setting.source === 'default' ? 'Not set' : 'Set — type to replace') : setting.default?.text ?? ''}
                    value={text(setting)} onkeydown={commitOnEnter} onchange={event => void storeText(setting, event.currentTarget)} />
                {/if}
              </div>
              {#if asking?.name === setting.name}
                <p class="setting-confirm" role="alert">
                  <span>{asking.message}</span>
                  <button class="text-link" type="button" data-action="confirm" onclick={() => answer(true)}>{asking.action}</button>
                  <button class="text-link" type="button" data-action="cancel" onclick={() => answer(false)}>Cancel</button>
                </p>
              {/if}
            </li>
          {/each}
        </ul>
      </section>
    {/each}
  </div>
</div>
{/if}
</section>

<style>
  .settings-layout { display: grid; grid-template-columns: 220px minmax(0, 1fr); gap: 24px; align-items: start; }
  .settings-side { position: sticky; top: 12px; display: grid; gap: 12px; min-width: 0; }
  /* The field keeps the sidebar's width; its input gives way to the clear button. */
  .settings-side :global(.result-filter-control) { width: 100%; min-width: 0; box-sizing: border-box; }
  .settings-side :global(.result-filter-control input) { width: 0; }
  .settings-empty { margin: 8px 0 0; color: var(--muted); font-size: var(--font-md); }
  nav { display: grid; gap: 2px; }
  nav button, .settings-modified button { display: flex; align-items: center; justify-content: space-between; gap: 8px; min-height: 32px; padding: 4px 10px;
    border-radius: var(--radius-md); font: inherit; font-size: var(--font-md); text-align: left; cursor: pointer; }
  small { color: var(--faint); font-size: var(--font-sm); font-variant-numeric: tabular-nums; }
  .settings-modified { display: grid; padding-top: 12px; border-top: 1px solid var(--border); }
  .settings-sign-out { --app-icon-size: 16px; }
  .settings-separator { height: 1px; margin: 10px 0; background: var(--border); }
  .settings-policy { margin: 0; color: var(--muted); font-size: var(--font-sm); line-height: 1.5; }

  .settings-list { display: grid; gap: 24px; min-width: 0; max-width: 860px; }
  .settings-list > section { border-radius: var(--radius-lg); padding: 4px 16px; scroll-margin-top: 12px; }
  h2 { display: flex; align-items: center; gap: 6px; margin: 12px 0 8px; font-size: var(--font-base); font-weight: 600; }
  /* Short controls sit beside the text; text and list editors get the full width below it. */
  /* The gutter marks a changed setting. */
  .setting-rows > li { padding-left: 12px; margin-left: -12px; border-top: 1px solid var(--border); border-left: 2px solid transparent; }
  li.long { grid-template-columns: minmax(0, 1fr); }
  li.modified { border-left-color: var(--accent); }
  .setting-title { display: flex; align-items: baseline; flex-wrap: wrap; gap: 4px 10px; }
  .setting-title :global(.help-button) { align-self: center; margin-left: -4px; }
  code { color: var(--faint); font-size: var(--font-sm); }
  p :global(.text-link code) { color: inherit; white-space: nowrap; }
  .setting-title .text-link { font-size: var(--font-sm); }
  .setting-configured { max-width: 260px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .setting-note { color: var(--faint); font-size: var(--font-sm); }
  .setting-error { color: var(--danger); }
  .setting-confirm { grid-column: 1 / -1; display: flex; align-items: baseline; justify-content: flex-end; flex-wrap: wrap; gap: 2px 14px; margin: 0; color: var(--text); cursor: default; }
  .setting-confirm [data-action="confirm"] { color: var(--danger); }

  .setting-control { display: flex; justify-content: flex-end; min-width: 0; }
  li.long .setting-control { justify-content: stretch; }
  .setting-control .field { min-height: 34px; padding: 6px 10px; font: inherit; font-size: var(--font-md); }
  .setting-control input.field { width: 120px; }
  .setting-control select.field { min-width: 160px; }
  li.long .setting-control :is(input.field, textarea.field, .setting-items) { width: 100%; max-width: 560px; }
  .setting-control textarea { resize: vertical; }
  .setting-lock { display: grid; flex: none; color: var(--faint); --app-icon-size: 13px; }
  .setting-readonly { display: flex; align-items: center; gap: 6px; max-width: 320px; min-width: 0; color: var(--muted); }
  /* Long paths lose their ancestors first. */
  .setting-path { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; direction: rtl; text-align: left; }

  .setting-items { display: grid; grid-template-columns: minmax(0, 1fr); min-width: 0; padding: 2px; }
  .setting-item { display: flex; align-items: center; gap: 8px; padding: 2px 2px 2px 8px; border-bottom: 1px solid var(--border); }
  .setting-item .setting-path { flex: 1; }
  .setting-item .button { display: grid; place-items: center; flex: none; width: 26px; height: 26px; padding: 0; --app-icon-size: 14px; }
  .setting-items input { min-width: 0; min-height: 30px; padding: 4px 8px; border: 0; background: transparent; color: var(--text); font: inherit; outline: none; }
  .setting-items input::placeholder { color: var(--faint); }

  /* Only phones show the title; without it the page starts with its content. */
  @media (min-width: 641px) { .page-heading { margin: 0; } }
  @media (max-width: 640px) {
    .settings-layout { grid-template-columns: minmax(0, 1fr); gap: 12px; }
    .settings-side { position: static; }
    /* Categories become one scrolling row. */
    nav { display: flex; overflow-x: auto; gap: 4px; padding-bottom: 2px; }
    nav button { flex: none; white-space: nowrap; }
    .settings-separator { display: none; }
    .setting-control .field, .setting-items input { font-size: var(--font-lg); }
    .setting-readonly { max-width: 45vw; }
  }
</style>
