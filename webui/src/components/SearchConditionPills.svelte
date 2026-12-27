<script lang="ts">
  import { conditionPills, rankingPills, type ConditionPill, type PreferenceCondition } from '../domains/search/applied-conditions';
  import type { SearchConditions } from '../domains/search/config-state';
  import type { SearchResultMode } from '../domains/search/model';

  interface Props {
    mode: SearchResultMode;
    conditions: SearchConditions;
    songLength?: number;
    /** Preferred conditions that currently rank these results. */
    ranking?: readonly PreferenceCondition[];
    /** Opens the pill's setting for editing. */
    onedit?: (pill: ConditionPill) => void;
  }

  let { mode, conditions = $bindable(), songLength, ranking = [], onedit }: Props = $props();
  let pills = $derived([
    ...conditionPills(mode, conditions, songLength).map(pill => ({ ...pill, ranking: false })),
    ...rankingPills(ranking, conditions).map(pill => ({ ...pill, ranking: true })),
  ]);
</script>

{#if pills.length}
  <div class="result-condition-pills">
    {#each pills as pill, index}
      <!-- Ranking reads as a sentence: "Prefer exact title then unlocked". -->
      {#if pill.ranking}<span class="ranking-order" title={pills[index - 1]?.ranking ? 'Ranks below the previous' : undefined}>{pills[index - 1]?.ranking ? 'then' : 'Prefer'}</span>{/if}
      {@const label = pill.ranking ? pill.label.replace(/^prefer:? /, '') : pill.label}
      <span class="badge search-condition-pill" class:ranking={pill.ranking}>{#if onedit}<button type="button" class="search-condition-pill-edit" data-action="edit-condition" onclick={() => onedit(pill)}>{label}</button>{:else}{label}{/if}<button type="button" class="button quiet" data-action="remove-condition" aria-label={pill.removeLabel} onclick={pill.remove}>×</button></span>
    {/each}
  </div>
{/if}
