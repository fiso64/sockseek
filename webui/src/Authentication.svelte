<script lang="ts">
  import DocumentationLink from './components/DocumentationLink.svelte';
  import { onMount } from 'svelte';
  import LazyView from './components/LazyView.svelte';
  import { ViewLoader } from './app/view-loader.svelte';
  import LoadingIndicator from './components/LoadingIndicator.svelte';
  import { browserSession } from './api/session.svelte';

  const application = new ViewLoader(() => import('./App.svelte'));

  let loading = $state(true);
  let showLoading = $state(false);
  let pending = $state(false);
  let error = $state<string | null>(null);
  let username = $state('');
  let password = $state('');

  async function bootstrap(): Promise<void> {
    loading = true;
    showLoading = false;
    error = null;
    const timer = setTimeout(() => { showLoading = true; }, 150);
    try { await browserSession.refresh(); }
    catch (cause) { error = failureMessage(cause); }
    finally { clearTimeout(timer); loading = false; }
  }

  onMount(() => {
    void bootstrap();
    const check = () => {
      if (!document.hidden && browserSession.data?.authenticationEnabled)
        void browserSession.refresh().catch(() => { /* The app reports connectivity failures. */ });
    };
    document.addEventListener('visibilitychange', check);
    return () => document.removeEventListener('visibilitychange', check);
  });

  async function login(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (pending) return;
    pending = true;
    error = null;
    try { await browserSession.login(username, password); }
    catch (cause) { error = failureMessage(cause); }
    finally { pending = false; password = ''; }
  }

  function failureMessage(cause: unknown): string {
    return cause instanceof TypeError ? 'Unable to reach the server. Check your connection and try again.'
      : cause instanceof Error ? cause.message : 'Unable to contact Sockseek.';
  }
</script>

{#if loading}
  <main class="session-screen">{#if showLoading}<LoadingIndicator label="Checking session" />{/if}</main>
{:else if browserSession.data?.authenticated}
  <LazyView view={application}>
    {#snippet children(App)}<App />{/snippet}
  </LazyView>
{:else}
  <main class="session-screen login-screen">
    <section class="panel login-card" aria-label="Sockseek login">
      <header>
        <div class="login-heading">
          <div class="brand">
            <img class="brand-mark" src="sockseek-logo.svg" alt="" />
            <div class="brand-copy"><strong>sockseek</strong></div>
          </div>
          <DocumentationLink quiet />
        </div>
        {#if !browserSession.data}<h1>Connection unavailable</h1>{/if}
      </header>
      {#if browserSession.data}
        {#if browserSession.notice}<p class="login-notice" role="status">{browserSession.notice}</p>{/if}
        <form class="config-stack" onsubmit={login} aria-label="Log in to Sockseek" aria-busy={pending}>
          <label>Username<input class="field" name="username" autocomplete="username" autocapitalize="none" spellcheck="false" required readonly={pending} bind:value={username} /></label>
          <label>Password<input class="field" name="password" type="password" autocomplete="current-password" required readonly={pending} bind:value={password} /></label>
          {#if error}<p class="login-error" role="alert">{error}</p>{/if}
          <button class="button auth-button primary" type="submit" disabled={pending}>{pending ? 'Logging in…' : 'Log in'}</button>
        </form>
      {:else}
        {#if error}<p class="login-error" role="alert">{error}</p>{/if}
        <button class="button auth-button" type="button" onclick={() => void bootstrap()}>Retry connection</button>
      {/if}
    </section>
  </main>
{/if}

<style>
  .session-screen { min-height: 100dvh; display: grid; place-items: center; padding: 24px 20px; background: var(--bg); }
  .login-screen {
    position: relative;
    isolation: isolate;
    background-image:
      radial-gradient(ellipse 70% 85% at 28% 28%, color-mix(in srgb, var(--accent) 16%, transparent), transparent 75%),
      radial-gradient(ellipse 65% 75% at 76% 72%, rgb(111 104 190 / 12%), transparent 75%),
      radial-gradient(ellipse 55% 45% at 58% 42%, rgb(78 143 166 / 7%), transparent 80%);
  }
  .login-screen::before {
    content: '';
    position: absolute;
    inset: 0;
    pointer-events: none;
    opacity: .045;
    /* A small, static tile adds grain without animating or filtering the page. */
    background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='180' height='180'%3E%3Cfilter id='grain'%3E%3CfeTurbulence type='fractalNoise' baseFrequency='.85' numOctaves='3' stitchTiles='stitch'/%3E%3CfeColorMatrix type='saturate' values='0'/%3E%3C/filter%3E%3Cpath fill='%23808080' filter='url(%23grain)' d='M0 0h180v180H0z'/%3E%3C/svg%3E");
  }
  .login-card { position: relative; width: min(100%, 360px); display: grid; gap: 20px; padding: 24px; border-radius: var(--radius-lg); }
  header { display: grid; gap: 20px; }
  .login-heading { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 4px; }
  .brand { padding: 0; }
  form { gap: 16px; }
  h1, p { margin: 0; }
  h1 { font-size: var(--font-xl); font-weight: 600; }
  .config-stack input { min-height: 36px; padding: 8px 12px; }
  p { color: var(--muted); font-size: var(--font-md); line-height: 1.5; overflow-wrap: anywhere; }
  .login-notice { padding: 12px; border: 1px solid var(--border); border-radius: var(--radius-md); background: var(--surface-subtle); }
  .login-error { padding: 12px; border: 1px solid color-mix(in srgb, var(--danger) 35%, var(--border)); border-radius: var(--radius-md); background: color-mix(in srgb, var(--danger) 7%, var(--surface)); color: var(--danger); }
  @media (max-width: 640px) {
    .config-stack input { min-height: 44px; font-size: var(--font-lg); }
    button { min-height: 44px; }
  }
</style>
