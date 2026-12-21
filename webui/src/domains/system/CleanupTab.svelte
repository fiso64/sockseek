<script lang="ts">
  import { DaemonHttpClient } from '../../api/http';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';
  import { formatCount } from '../../app/format';
  import Modal from '../../components/Modal.svelte';
  import Notice from '../../components/Notice.svelte';
  import Icon from '../../components/Icon.svelte';

  const groups = [
    { id: 'jobs', title: 'Jobs & searches', actions: [
      { id: 'searches', title: 'Delete all completed searches', category: 'Searches' },
      { id: 'jobs', title: 'Delete all completed download jobs', category: 'Downloads' },
    ] },
    { id: 'transfers', title: 'Transfer history', actions: [
      { id: 'downloads', title: 'Delete all completed downloads', direction: 'Download' },
      { id: 'uploads', title: 'Delete all completed uploads', direction: 'Upload' },
    ] },
  ] as const;
  type Action = typeof groups[number]['actions'][number];
  let confirming = $state<Action | null>(null);
  let pending = $state(false);
  let error = $state<string | null>(null);
  let result = $state<string | null>(null);
  const http = new DaemonHttpClient();

  async function remove(): Promise<void> {
    if (!confirming || pending) return;
    const action = confirming;
    pending = true;
    error = null;
    result = null;
    try {
      if ('category' in action) {
        const receipt = await http.post<Schema<'DeleteCompletedJobsResponseDto'>>('/jobs/delete-completed', { category: action.category });
        result = `${formatCount(receipt.deletedJobs)} jobs deleted from ${formatCount(receipt.deletedSubmissions)} submissions.${receipt.skippedSubmissions ? ` ${formatCount(receipt.skippedSubmissions)} submissions kept because they are still active.` : ''}`;
      } else {
        const receipt = await daemonApi.removeTransfers(action.direction, {});
        const failed = Number(receipt.failedCount) + Number(receipt.rejectedCount);
        result = `${formatCount(receipt.succeededCount)} ${action.direction.toLowerCase()}s removed.${failed ? ` ${formatCount(failed)} could not be removed.` : ''}`;
      }
      confirming = null;
    } catch (cause) { error = cause instanceof Error ? cause.message : 'Cleanup failed.'; }
    finally { pending = false; }
  }
</script>

<section class="panel dim cleanup-actions" aria-label="Cleanup">
  {#if result}<Notice ondismiss={() => result = null}>{result}</Notice>{/if}
  <div class="cleanup-groups">
    {#each groups as group}
      <section aria-labelledby={`cleanup-group-${group.id}`}>
        <h2 id={`cleanup-group-${group.id}`}>{group.title}</h2>
        <div class="cleanup-action-buttons">
          {#each group.actions as action}
            <button class="button danger cleanup-action" data-testid={`cleanup-${action.id}`} onclick={() => { confirming = action; error = null; }}>
              <Icon name="trash" /><span>{action.title}</span>
            </button>
          {/each}
        </div>
      </section>
    {/each}
  </div>
</section>

{#if confirming}
  <Modal title={`${confirming.title}?`} compact locked={pending} onclose={() => confirming = null}>
    <div class="confirmation">
      <p>Includes failed, cancelled and interrupted entries.{#if 'direction' in confirming}{' '}Files and statistics are kept.{/if}</p>
      {#if error}<Notice variant="unavailable">{error}</Notice>{/if}
      <div class="confirmation-actions">
        <button class="button auth-button" disabled={pending} onclick={() => confirming = null}>Cancel</button>
        <button class="button primary danger auth-button" data-testid="cleanup-confirm" disabled={pending} onclick={() => void remove()} aria-keyshortcuts="Control+Enter">{pending ? 'Working…' : 'category' in confirming ? 'Delete' : 'Remove'}</button>
      </div>
    </div>
  </Modal>
{/if}

<style>
  .cleanup-actions { display: grid; gap: 20px; width: 100%; max-width: 42rem; padding: 20px; }
  h2 { margin: 0 0 12px; font-size: var(--font-md); font-weight: 600; }
  .cleanup-groups { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 24px; }
  .cleanup-groups > section { min-width: 0; }
  .cleanup-action-buttons { display: grid; gap: 8px; }
  .cleanup-action { display: flex; align-items: center; gap: 8px; min-height: 40px; padding: 8px 16px; text-align: left; font-size: var(--font-md); }
  .cleanup-action span { min-width: 0; }
  .cleanup-action :global(.app-icon) { --app-icon-size: 16px; flex-shrink: 0; }
  .confirmation { display: grid; gap: 12px; }
  .confirmation p { margin: 0; color: var(--muted); font-size: var(--font-md); line-height: 1.5; }
  .confirmation-actions { display: flex; justify-content: flex-end; gap: 8px; }
  @media (max-width: 640px) { .cleanup-groups { grid-template-columns: minmax(0, 1fr); } }
</style>
