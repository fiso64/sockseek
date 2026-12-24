<script lang="ts">
  import type { Snippet } from 'svelte';
  import { appPath } from '../app/paths';
  import { settingPath } from '../app/route';

  /**
   * A link to one setting, or to the section of the setting named by `section` when the reader has several to look at.
   * It navigates in place, so whatever holds it (a dialog, say) closes through onfollow.
   */
  let { setting, section, onfollow, class: className = 'text-link', label, children }: {
    setting?: string; section?: string; onfollow?: () => void; class?: string; label?: string; children: Snippet;
  } = $props();
  const path = $derived(appPath(settingPath(setting ? { setting } : { section: section! })));

  function follow(event: MouseEvent): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    onfollow?.();
    window.history.pushState(null, '', path);
    window.dispatchEvent(new PopStateEvent('popstate'));
  }
</script>

<a class={className} href={path} aria-label={label} title={label} data-setting-link={setting ?? section} onclick={follow}>{@render children()}</a>
