<script lang="ts">
  import { matchedText } from './MatchedText.svelte';
  import type { UserLinkActions } from '../app/navigation';
  import { userEntries } from '../domains/users/user-menu';
  import { contextMenu, showMenu } from '../lib/menu.svelte';
  import { activateOnKey } from '../lib/text-selection';

  interface Props {
    highlight?: RegExp;
    username: string;
    actions: UserLinkActions;
    title?: string;
  }

  let { highlight, username, actions, title }: Props = $props();
  let root = $state<HTMLSpanElement | null>(null);
  const entries = () => userEntries(username, actions);

  function toggle(event: Event): void {
    event.stopPropagation();
    showMenu(entries(), root!);
  }
</script>

<!-- Not a <button>: browsers do not let people select a button's text. The outer span is the layout's. -->
<span class="username-link-control"><span bind:this={root} role="button" tabindex="0" class="username-link" title={title ?? `Actions for ${username}`} aria-label={`Actions for ${username}`}
  aria-haspopup="menu" use:contextMenu={entries}
  onclick={toggle} onkeydown={(event) => activateOnKey(event, toggle)}>{@render matchedText(username, highlight)}</span></span>
