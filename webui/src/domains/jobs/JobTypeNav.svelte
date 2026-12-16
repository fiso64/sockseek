<script module lang="ts">
  import type { AppIconName } from '../../app/icons';
  import type { NewJobChoice } from './submission';

  const groups: { title: string; choices: { value: NewJobChoice; label: string; detail: string; icon: AppIconName }[] }[] = [
    { title: 'Search', choices: [
      { value: 'song', label: 'Song', detail: 'Find and download one song', icon: 'track' },
      { value: 'album', label: 'Album', detail: 'Find and download one album', icon: 'album' },
      { value: 'artist', label: 'Artist', detail: 'Download an artist\'s albums or songs', icon: 'user' },
    ] },
    { title: 'From file', choices: [
      { value: 'csv', label: 'CSV file', detail: 'CSV of songs and albums', icon: 'upload-file' },
      { value: 'list', label: 'List file', detail: 'List of nested sources', icon: 'upload-file' },
    ] },
    { title: 'From source', choices: [
      { value: 'spotify', label: 'Spotify', detail: 'Playlist, album, or saved library', icon: 'spotify' },
      { value: 'youtube', label: 'YouTube', detail: 'Playlist URL', icon: 'youtube' },
      { value: 'soundcloud', label: 'SoundCloud', detail: 'Track or playlist URL', icon: 'soundcloud' },
      { value: 'bandcamp', label: 'Bandcamp', detail: 'Track, album, wishlist, or artist URL', icon: 'bandcamp' },
      { value: 'musicbrainz', label: 'MusicBrainz', detail: 'Release, release group, collection or artist URL', icon: 'musicbrainz' },
      { value: 'soulseek-link', label: 'Soulseek link', detail: 'File or directory slsk:// link', icon: 'soulseek' },
    ] },
  ];
  export function jobChoiceMetadata(value: NewJobChoice) {
    if (value === 'string') return { label: 'Text input', detail: 'Song or album search text' };
    return groups.flatMap((group) => group.choices).find((choice) => choice.value === value)!;
  }
</script>

<script lang="ts">
  import Icon from '../../components/Icon.svelte';
  let { value, onchange, searchesOnly = false }: {
    value: NewJobChoice; onchange: (value: NewJobChoice) => void;
    /** Only a song or an album can be chosen, not a file or a source. */
    searchesOnly?: boolean;
  } = $props();
</script>

<aside class="new-job-type-nav" aria-label="Job type">
  {#each searchesOnly ? [{ ...groups[0]!, choices: groups[0]!.choices.filter(choice => choice.value !== 'artist') }] : groups as group (group.title)}
    {#if group.title === 'From source'}
      <details class="new-job-source-disclosure">
        <summary>From source</summary>
        <div class="new-job-source-options">
          <p>UI support for these sources is experimental.</p>
          {@render choices(group)}
        </div>
      </details>
    {:else}
      <section>
        <h3>{group.title}</h3>
        {@render choices(group)}
      </section>
    {/if}
  {/each}
</aside>

{#snippet choices(group: (typeof groups)[number])}
  {#each group.choices as choice (choice.value)}
    <button type="button" class:active={value === choice.value} class="choice new-job-type-choice" data-testid={`job-type-${choice.value}`} onclick={() => onchange(choice.value)}>
      <Icon name={choice.icon} />
      <span><strong>{choice.label}</strong></span>
    </button>
  {/each}
{/snippet}
