<script lang="ts" module>
  /** Where the manual explains what the UI can only hint at. Paths are relative
   * to the manual's root. */
  export const manualPages = {
    rankingAndFiltering: 'downloading/ranking-and-filtering.html',
    downloadModes: 'downloading/download-modes.html',
    nameFormat: 'downloading/name-format.html',
    onComplete: 'downloading/on-complete.html',
    rateLimits: 'downloading/troubleshoot.html#rate-limits',
    csvInput: 'downloading/auto-downloads.html#csv-file',
    lidarr: 'integrations/lidarr.html',
    spotifyInput: 'downloading/auto-downloads.html#spotify',
    soundcloudInput: 'downloading/auto-downloads.html#soundcloud',
    youtubeKey: 'downloading/auto-downloads.html#getting-a-youtube-api-key',
    listInput: 'downloading/auto-downloads.html#list-file',
    profiles: 'using-sockseek/configuration.html#configuration-profiles',
    sharing: 'using-sockseek/sharing.html',
    connectivity: 'using-sockseek/daemon.html#ports-and-connectivity',
    remoteCli: 'using-sockseek/daemon.html#remote-cli',
  } as const;

  /** The manual's address: the copy bundled with the daemon, or the published
   * one when the daemon does not serve it (--no-docs). Both share one layout,
   * but the published one follows the newest version: `from=app` lets it
   * explain a page or section this daemon still links to and it has moved. */
  export const manualUrl = (page = ''): string => {
    if (document.documentElement.hasAttribute('data-docs')) return `docs/${page}`;
    const [path, anchor] = page.split('#');
    return `https://fiso64.github.io/sockseek/${path}?from=app${anchor ? `#${anchor}` : ''}`;
  };
</script>

<script lang="ts">
  import type { Snippet } from 'svelte';

  /** A link to one topic in the manual. A class replaces the inline-link look, e.g. for a menu row. */
  let { topic, class: className = 'text-link', label, children }: {
    topic: keyof typeof manualPages; class?: string; label?: string; children: Snippet;
  } = $props();
</script>

<a class={className} href={manualUrl(manualPages[topic])} target="_blank" rel="noopener" aria-label={label} title={label} data-testid={`manual-${topic}`}>{@render children()}</a>
