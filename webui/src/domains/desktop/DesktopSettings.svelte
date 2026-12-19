<script lang="ts">
  import { desktop, desktopLocal, type DesktopOptions, type DesktopSwitch } from './shell.svelte';

  type Switch = { name: DesktopSwitch; title: string; detail: string };
  const switches: Switch[] = [
    { name: 'autostart', title: 'Start with the computer', detail: 'Sockseek starts in the tray when you sign in to this computer.' },
    { name: 'closeToTray', title: 'Keep running when the window is closed',
      detail: 'Sockseek stays in the tray, and downloads and sharing continue. When off, closing the window quits Sockseek.' },
  ];
  const notifications: Switch[] = [
    { name: 'notifyMessages', title: 'Private messages', detail: 'When someone sends you a message.' },
    { name: 'notifyMentions', title: 'Mentions in rooms', detail: 'When someone mentions you in a room you have joined.' },
    { name: 'notifyWishlists', title: 'Wishlists', detail: 'When a wishlist finds an item, or downloads it if the wishlist downloads what it finds.' },
  ];
  const downloads: Switch[] = [
    { name: 'notifySongs', title: 'Songs', detail: 'When a song has downloaded or failed.' },
    { name: 'notifyAlbums', title: 'Albums', detail: 'When an album has downloaded or failed.' },
    { name: 'notifyFiles', title: 'Files and folders', detail: 'When a file or folder taken from a user’s shares has downloaded or failed.' },
    { name: 'notifyLists', title: 'Lists', detail: 'When a list of songs or albums, such as an imported playlist, has finished. Its items are not announced one by one.' },
  ];
  let options = $state<DesktopOptions | null>(null);
  let error = $state<string | null>(null);
  const failed = (cause: unknown) => { error = cause instanceof Error ? cause.message : String(cause); };
  desktop!.options().then(value => { options = value; }, failed);

  function toggle(name: DesktopSwitch): void {
    if (!options) return;
    error = null;
    desktop!.setOption(name, !options[name]).then(value => { options = value; }, failed);
  }
</script>

{#snippet rows(list: Switch[])}
  {#each list as { name, title, detail } (name)}
    <!-- The switch is the keyboard control; the row is a larger target for the pointer. -->
    <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
    <li class="toggles" onclick={event => { if (!(event.target as Element).closest('button')) toggle(name); }}>
      <div>
        <div class="setting-title"><strong>{title}</strong></div>
        <p>{detail}</p>
      </div>
      <button class="choice setting-switch" type="button" role="switch" data-desktop-option={name} aria-label={title}
        aria-checked={options?.[name] === true} disabled={!options} onclick={() => toggle(name)}>
        <span class="switch large" class:on={options?.[name] === true} aria-hidden="true"></span>
      </button>
    </li>
  {/each}
{/snippet}

<section class="panel dim" aria-label="Desktop">
  <h2>Desktop</h2>
  <ul class="setting-rows">
    {@render rows(switches)}
    <li>
      <div>
        <div class="setting-title"><strong>Connection</strong></div>
        <p>{options?.server ? `This app shows the Sockseek server at ${options.server}` : 'This app runs Sockseek on this computer. It can show a Sockseek server instead.'}</p>
      </div>
      <button class="button" id="desktop-connection" type="button" onclick={() => desktop!.chooseConnection().catch(failed)}>Change…</button>
    </li>
    <li>
      <div>
        <div class="setting-title"><strong>Logs</strong></div>
        <p>{desktopLocal.yes ? 'What this app and the Sockseek it runs wrote, for when something goes wrong.' : 'What this app wrote, for when something goes wrong.'}</p>
      </div>
      <button class="button" id="desktop-logs" type="button" onclick={() => desktop!.showLogs().catch(failed)}>Open folder</button>
    </li>
  </ul>
  {#if error}<p class="desktop-error" role="alert">{error}</p>{/if}
</section>

<section class="panel dim" aria-label="Notifications">
  <h2>Notifications</h2>
  <p class="section-note">Shown while the window is not in front.</p>
  <ul class="setting-rows">{@render rows(notifications)}</ul>
</section>

<section class="panel dim" aria-label="Download notifications">
  <h2>Download notifications</h2>
  <p class="section-note">Shown while the window is not in front, by what was downloaded.</p>
  <ul class="setting-rows">{@render rows(downloads)}</ul>
</section>

<style>
  section { border-radius: var(--radius-lg); padding: 4px 16px; }
  h2 { margin: 12px 0 8px; font-size: var(--font-base); font-weight: 600; }
  .section-note { margin: 0 0 4px; color: var(--muted); font-size: var(--font-md); }
  .desktop-error { margin: 0 0 12px; color: var(--danger); font-size: var(--font-md); }
</style>
