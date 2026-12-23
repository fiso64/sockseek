<script lang="ts">
  import ManualLink from './ManualLink.svelte';
  import HelpPopover from './HelpPopover.svelte';
  import SettingLink from './SettingLink.svelte';
  import type { DownloadOptionCapabilities, DownloadOptions } from '../domains/jobs/download-options';

  interface Props {
    value: DownloadOptions;
    capabilities: DownloadOptionCapabilities;
    mixedFields?: ReadonlySet<keyof DownloadOptions>;
    onfieldchange?: (field: keyof DownloadOptions) => void;
  }

  let { value = $bindable(), capabilities, mixedFields = new Set(), onfieldchange }: Props = $props();
  const nameFormatId = $props.id();
</script>

<div class="config-sections">
  <section class="panel subtle config-section">
    <h3>Output</h3>
    <div class="config-grid text-fields">
      <label>
        <span>Output directory</span>
        <input class="field" type="text" bind:value={value.outputParentDir} placeholder={mixedFields.has('outputParentDir') ? 'Mixed defaults' : 'Default'} oninput={() => onfieldchange?.('outputParentDir')} />
      </label>
      {#if capabilities.nameFormat ?? true}
        <!-- The help button sits beside the label, not inside it, so the field keeps its plain name. -->
        <div>
          <span><label for={nameFormatId}>Name format</label> <HelpPopover title="Name format" testId="name-format-help"><span>A template for file names and folders, for example <code>{'{artist}/{album}/{title}'}</code>. Leave it empty for the default, which keeps each file's name inside its album folder, inside any list folder.</span> <ManualLink topic="nameFormat">Name format</ManualLink></HelpPopover></span>
          <input id={nameFormatId} class="field" type="text" bind:value={value.nameFormat} placeholder={mixedFields.has('nameFormat') ? 'Mixed defaults' : 'Default'} oninput={() => onfieldchange?.('nameFormat')} />
        </div>
      {/if}
    </div>
  </section>

  <section class="panel subtle config-section">
    <h3>Behavior</h3>
    <div class="config-check-with-help">
      <label class="config-check"><input type="checkbox" bind:checked={value.skipExisting} indeterminate={mixedFields.has('skipExisting')} onchange={() => onfieldchange?.('skipExisting')} /> Skip existing downloads{#if mixedFields.has('skipExisting')} <small>(mixed defaults)</small>{/if}</label>
      <HelpPopover title="Skip existing downloads" testId="skip-existing-help">
        {#if capabilities.libraryCheck}
          <span>Skips songs and albums this server has downloaded before, wherever their files are now, and items found in your <SettingLink section="skip-music-dir">music folders</SettingLink>. A file already at its download location is also kept. When off, everything is downloaded and existing files are replaced.</span>
        {:else}
          <span>Keeps a file that is already at its download location instead of downloading it again. When off, the file is downloaded and replaces it.</span>
        {/if}
      </HelpPopover>
    </div>
    {#if capabilities.albumFolderEnrichment}
      <div class="config-check-with-help">
        <label class="config-check"><input type="checkbox" bind:checked={value.loadFullAlbumFolder} indeterminate={mixedFields.has('loadFullAlbumFolder')} onchange={() => onfieldchange?.('loadFullAlbumFolder')} /> Load full album folder before downloading{#if mixedFields.has('loadFullAlbumFolder')} <small>(mixed defaults)</small>{/if}</label>
        <HelpPopover title="Load full album folder" testId="album-folder-help">For album folder downloads, loads files the search result may have omitted by browsing the user's shares. This guarantees that the downloaded folders are complete, but might result in undesired extra junk in rare cases. When off, track counts and album quality are checked only against the files found by the search, so a folder can be rejected for too few tracks although it has enough, or accepted although it has too many.</HelpPopover>
      </div>
    {/if}
    {#if capabilities.playlistOutput}
      <label class="config-check"><input type="checkbox" bind:checked={value.writePlaylist} indeterminate={mixedFields.has('writePlaylist')} onchange={() => onfieldchange?.('writePlaylist')} /> Create .m3u playlist{#if mixedFields.has('writePlaylist')} <small>(mixed defaults)</small>{/if}</label>
    {/if}
  </section>
</div>
