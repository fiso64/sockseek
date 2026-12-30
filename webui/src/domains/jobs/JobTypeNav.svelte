<script module lang="ts">
  import type { AppIconName } from '../../app/icons';
  import type { NewJobChoice } from './submission';
  import { ARTIST_MARK } from './kind';

  const groups: { title: string; choices: { value: NewJobChoice; label: string; detail: string; icon: AppIconName;
    /** The label a job of this type carries in a job list, which leads its choice here. */
    mark?: { word: string; tone: string } }[] }[] = [
    { title: 'Search', choices: [
      { value: 'song', label: 'Song', detail: 'Find and download one song', icon: 'track', mark: { word: 'TRACK', tone: 'song' } },
      { value: 'album', label: 'Album', detail: 'Find and download one album', icon: 'album', mark: { word: 'ALBUM', tone: 'album' } },
      { value: 'artist', label: 'Artist', detail: 'Download an artist\'s albums or songs', icon: 'user', mark: ARTIST_MARK },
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
  let { value = null, onchange, searchesOnly = false }: {
    /** The type chosen before, when the choice is made again. */
    value?: NewJobChoice | null; onchange: (value: NewJobChoice) => void;
    /** Only a song or an album can be chosen, not a file or a source. */
    searchesOnly?: boolean;
  } = $props();
</script>

<!-- The first screen of the dialog: what to download. The searches lead, with what each one is. -->
<div class="new-job-type-nav" role="group" aria-label="Job type">
  {#each searchesOnly ? [{ ...groups[0]!, choices: groups[0]!.choices.filter(choice => choice.value !== 'artist') }] : groups as group (group.title)}
    {@const leading = group.title === 'Search'}
    <section>
      {#if !leading}<h3 class="section-title">{group.title}</h3>{/if}
      {#if group.title === 'From source'}<p>UI support for these sources is experimental.</p>{/if}
      <div class="new-job-type-choices" class:leading>
        {#each group.choices as choice (choice.value)}
          <button type="button" class:active={value === choice.value} class="choice new-job-type-choice" data-testid={`job-type-${choice.value}`}
            aria-label={choice.label} onclick={() => onchange(choice.value)}>
            {#if choice.mark}
              <span class="file-type-mark job-kind-mark" data-kind={choice.mark.tone} aria-hidden="true">{choice.mark.word}</span>
              <small>{choice.detail}</small>
            {:else}
              <Icon name={choice.icon} />
              <strong>{choice.label}</strong>
            {/if}
          </button>
        {/each}
      </div>
    </section>
  {/each}
</div>
