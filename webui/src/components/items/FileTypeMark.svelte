<script module lang="ts">
  import type { FileTypeMark } from '../../domains/presentation/file-types';

  export { fileTypeMark };
</script>

<!-- A snippet rather than a component: result lists render one per file row. -->
{#snippet fileTypeMark(mark: FileTypeMark, className = '')}
  <span class={`file-type-mark ${className}`} data-family={mark.family} aria-hidden="true">{mark.format}</span>
{/snippet}
