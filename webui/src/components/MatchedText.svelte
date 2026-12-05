<script module lang="ts">
  export { matchedText, matchedPath, matchedFileName };

  function foldAccents(value: string): string {
    return value.normalize('NFD').replace(/\p{M}/gu, '');
  }

  export function filterPattern(value?: string | null): RegExp | undefined {
    const literal = foldAccents(value?.trim() ?? '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    return literal ? new RegExp(literal, 'giu') : undefined;
  }

  function textParts(text: string, pattern?: RegExp) {
    if (!pattern) return;
    const parts: { start: number; end: number; matched: boolean }[] = [];
    const folded = foldAccents(text);
    // Map matches back to the original spelling, including any combining accents.
    const original: { start: number; end: number }[] = [];
    if (folded !== text) {
      for (const cluster of text.matchAll(/\P{M}\p{M}*/gu)) {
        const span = { start: cluster.index, end: cluster.index + cluster[0].length };
        for (let i = 0, length = foldAccents(cluster[0]).length; i < length; i++) original.push(span);
      }
    }
    let end = 0;
    for (const match of folded.matchAll(pattern)) {
      const start = Math.max(end, original[match.index]?.start ?? match.index);
      const next = match.index + match[0].length;
      const stop = original[next - 1]?.end ?? next;
      if (stop <= start) continue;
      if (end < start) parts.push({ start: end, end: start, matched: false });
      parts.push({ start, end: stop, matched: true });
      end = stop;
    }
    if (!parts.length) return;
    if (end < text.length) parts.push({ start: end, end: text.length, matched: false });
    return parts;
  }
</script>

{#snippet slice(text: string, parts: ReturnType<typeof textParts>, start: number, end: number)}
  {#if parts?.length}
    {#each parts as part}
      {#if part.end > start && part.start < end}
        {@const value = text.slice(Math.max(start, part.start), Math.min(end, part.end))}
        {#if part.matched}<mark class="filter-match">{value}</mark>{:else}{value}{/if}
      {/if}
    {/each}
  {:else}{text.slice(start, end)}{/if}
{/snippet}

{#snippet matchedText(text: string, pattern?: RegExp, start = 0)}
  {@render slice(text, textParts(text, pattern), start, text.length)}
{/snippet}

<!-- A file name whose extension is dimmed behind the name itself.
     A match across the dot stays one highlight. -->
{#snippet matchedFileName(text: string, pattern?: RegExp, start = 0, parts = textParts(text, pattern))}
  {@const dot = text.lastIndexOf('.')}
  {@const from = dot > start && dot > text.lastIndexOf('/') && dot > text.lastIndexOf('\\') ? dot : text.length}
  {#each parts ?? [{ start, end: text.length, matched: false }] as part}
    {#if part.end > start}
      {@const lo = Math.max(start, part.start)}
      {#if part.matched}<mark class="filter-match">{text.slice(lo, part.end)}</mark>
      {:else}{text.slice(lo, Math.max(lo, Math.min(part.end, from)))}{#if part.end > from}<span class="file-extension">{text.slice(Math.max(lo, from), part.end)}</span>{/if}{/if}
    {/if}
  {/each}
{/snippet}

{#snippet matchedPath(text: string, pattern: RegExp | undefined, parentLength: number, transfer = false, file = false)}
  {@const parts = textParts(text, pattern)}
  <span class="folder-path-ancestors"><bdi dir="ltr">{@render slice(text, parts, 0, parentLength)}</bdi></span><b class:folder-transfer-name={transfer}>{#if file}{@render matchedFileName(text, pattern, parentLength, parts)}{:else}{@render slice(text, parts, parentLength, text.length)}{/if}</b>
{/snippet}
