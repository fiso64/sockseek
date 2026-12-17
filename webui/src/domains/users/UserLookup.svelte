<script lang="ts">
  import ResultFilterControl from '../../components/ResultFilterControl.svelte';
  import type { UserBrowseView } from './session';

  interface Props {
    value: string;
    /** What Enter opens for a username: the view the page shows. A slsk:// link opens what it links to. */
    view: UserBrowseView;
    /** Asks for focus, as when a link typed into the search bar continues here. */
    focus?: boolean;
    onfocused?: () => void;
    onsubmit: (text: string) => void;
  }
  let { value = $bindable(), view, focus = false, onfocused, onsubmit }: Props = $props();
  let control = $state<ResultFilterControl>();
  $effect(() => {
    if (!focus || !control) return;
    control.focus();
    onfocused?.();
  });
  const label = $derived(view === 'shares' ? 'Browse user files' : 'Search users');
</script>

<div class="user-lookup">
  <ResultFilterControl bind:this={control} id="user-lookup" bind:value placeholder={`${label}…`} ariaLabel={label} clearLabel="Clear"
    onkeydown={(event) => {
      if (event.key !== 'Enter' || event.isComposing || !value.trim()) return;
      event.preventDefault();
      onsubmit(value);
    }} />
</div>
