<script lang="ts">
  import ManualLink from '../../components/ManualLink.svelte';
  import { copyText } from '../../lib/clipboard';
  import { onMount } from 'svelte';
  import { daemonHttp } from '../../api/http';
  import type { Schema } from '../../api/types';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import Modal from '../../components/Modal.svelte';
  import SwitchRow from '../../components/SwitchRow.svelte';

  let keys = $state<Schema<'ApiKeyDto'>[]>([]);
  let loading = $state(true);
  let pending = $state(false);
  type Scope = Schema<'ApiKeyScope'>;
  /** `includes` are the scopes one makes pointless to turn on beside it. */
  const scopes: Record<Scope, { name: string; about: string; includes?: Scope[] }> = {
    Manual: { name: 'Manual search and download', about: 'Search, and download files chosen from the results. Paths on the server are hidden.' },
    Downloads: { name: 'All downloads and library', about: 'Automatic downloads, history, wishlists, shares and users. Shows what you already have.', includes: ['Manual'] },
    Chat: { name: 'Chat', about: 'Chats, rooms and notifications.' },
    Lidarr: { name: 'Lidarr', about: 'The Lidarr integration.' },
    Full: { name: 'Full access', about: 'Everything, including settings and on-complete, which can run any command on the server.', includes: ['Manual', 'Downloads', 'Chat', 'Lidarr'] },
  };
  let error = $state<string | null>(null);
  let creating = $state(false);
  let name = $state('');
  let chosen = $state<Scope[]>([]);
  const included = $derived(new Set(chosen.flatMap(scope => scopes[scope].includes ?? [])));
  let created = $state<Schema<'CreatedApiKeyDto'> | null>(null);
  let revoking = $state<Schema<'ApiKeyDto'> | null>(null);
  let copyNotice = $state('');
  onMount(() => {
    const abort = new AbortController();
    void daemonHttp.get<Schema<'ApiKeyDto'>[]>('/auth/keys', abort.signal)
      .then(result => { keys = result; })
      .catch(cause => { if (!abort.signal.aborted) error = message(cause); })
      .finally(() => { loading = false; });
    return () => abort.abort();
  });

  function message(cause: unknown): string { return cause instanceof Error ? cause.message : 'Request failed.'; }

  async function create(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (pending) return;
    pending = true;
    error = null;
    try {
      created = await daemonHttp.post<Schema<'CreatedApiKeyDto'>>('/auth/keys', { name, scopes: chosen.filter(scope => !included.has(scope)) });
      keys = [...keys, created.key];
      copyNotice = '';
    } catch (cause) { error = message(cause); }
    finally { pending = false; }
  }

  async function revoke(): Promise<void> {
    if (!revoking || pending) return;
    pending = true;
    error = null;
    try {
      await daemonHttp.delete(`/auth/keys/${revoking.id}`);
      keys = keys.filter(key => key.id !== revoking!.id);
      revoking = null;
    } catch (cause) { error = message(cause); }
    finally { pending = false; }
  }

  async function copy(): Promise<void> {
    copyNotice = await copyText(created!.secret) ? 'Copied' : 'Select the key and copy it manually.';
  }

</script>

  <section class="panel dim settings-section" aria-labelledby="keys-heading">
    <div class="section-heading key-heading">
      <div><h2 id="keys-heading">API keys</h2><p>Connect the remote CLI or other integrations. <ManualLink topic="remoteCli">Remote CLI</ManualLink></p></div>
      <button class="button primary" disabled={loading || pending} onclick={() => { name = ''; chosen = []; created = null; error = null; creating = true; }}>Create API key</button>
    </div>
    {#if error && !creating && !revoking}<p class="error" role="alert">{error}</p>{/if}
    {#if loading}<LoadingIndicator />
    {:else if keys.length}
      <ul class="setting-rows" aria-label="API keys">
        {#each keys as key (key.id)}
          <li><div><div class="setting-title"><strong>{key.name}</strong></div><p>{key.scopes.map(scope => scopes[scope].name).join(', ')} · {new Date(key.createdAtUtc).toLocaleString()}</p></div>
            <button class="button" disabled={pending} aria-label={`Revoke ${key.name}`} onclick={() => { error = null; revoking = key; }}>Revoke</button></li>
        {/each}
      </ul>
    {:else if !error}<EmptyState class="inline-empty-state" title="No API keys yet" />{/if}
  </section>

{#if creating}
  <Modal title={created ? 'Save your API key' : 'Create API key'} compact locked={pending} {error} onclose={() => { creating = false; created = null; error = null; }}>
    {#if created}
      <p>This key is shown only once. Save it before closing this dialog.</p>
      <label>API key<input class="field auth-input" readonly value={created.secret} onfocus={event => event.currentTarget.select()} /></label>
    {:else}
      <form id="create-api-key" onsubmit={create}>
        <label>Name<input class="field auth-input" required maxlength="200" placeholder="Laptop CLI" bind:value={name} /></label>
        <div class="access">
          <span id="api-key-access">Access</span>
          <ul class="panel inset setting-rows" aria-labelledby="api-key-access">
            {#each Object.keys(scopes) as Scope[] as scope (scope)}
              <SwitchRow title={scopes[scope].name} detail={scopes[scope].about} testId={`api-key-scope-${scope.toLowerCase()}`} on={included.has(scope) || chosen.includes(scope)} disabled={included.has(scope)}
                onflip={() => (chosen = chosen.includes(scope) ? chosen.filter(other => other !== scope) : [...chosen, scope])} />
            {/each}
          </ul>
        </div>
      </form>
    {/if}
    {#snippet actions()}
      {#if created}
        <span class="copy-notice" role="status">{copyNotice}</span>
        <button class="button" onclick={() => void copy()}>Copy key</button>
      {:else}
        <button class="button primary" type="submit" form="create-api-key" disabled={pending || !name.trim() || !chosen.length} aria-keyshortcuts="Control+Enter">Create key</button>
      {/if}
    {/snippet}
  </Modal>
{/if}
{#if revoking}
  <Modal title="Revoke API key" compact locked={pending} {error} onclose={() => { revoking = null; error = null; }}>
    <p>Revoke “{revoking.name}”? Its clients will lose access.</p>
    {#snippet actions()}
      <button class="button primary danger" disabled={pending} onclick={() => void revoke()} aria-keyshortcuts="Control+Enter">Revoke key</button>
    {/snippet}
  </Modal>
{/if}

<style>
  .settings-section { border-radius: var(--radius-lg); padding: 16px; margin-bottom: 12px; }
  .section-heading { display: flex; align-items: center; justify-content: space-between; gap: 16px; }
  .section-heading > div { min-width: 0; overflow-wrap: anywhere; }
  .key-heading { flex-wrap: wrap; }
  .key-heading > div { flex: 1 1 280px; }
  h2 { margin: 0; font-size: var(--font-base); font-weight: 600; }
  p { margin: 4px 0 0; color: var(--muted); font-size: var(--font-md); line-height: 1.5; }
  button { flex-shrink: 0; }
  .settings-section > .setting-rows { margin: 8px 0 -8px; }
  .copy-notice { color: var(--muted); font-size: var(--font-md); }
  /* Stays for screen readers to announce into, without the gap beside it. */
  .copy-notice:empty { margin-right: -8px; }
  label, .access { display: grid; gap: 6px; color: var(--muted); font-size: var(--font-sm); }
  .access { margin-top: 16px; }
  .auth-input { width: 100%; min-height: 36px; padding: 8px 12px; font-size: var(--font-base); }
  .error { margin: 0; color: var(--danger); }
  .settings-section > .error { margin-top: 12px; }
  @media (max-width: 640px) {
    .auth-input { font-size: var(--font-lg); }
  }
</style>
