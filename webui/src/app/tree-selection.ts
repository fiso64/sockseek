/** The nearest explicit ancestor determines the selection inherited by a node. */
export function inheritedSelection(
  key: string,
  included: ReadonlySet<string>,
  excluded: ReadonlySet<string>,
  parentOf: (key: string) => string | null,
  selectedByDefault = false,
): boolean {
  if (!included.size && !excluded.size) return selectedByDefault;
  const visited = new Set<string>([key]);
  let parent = parentOf(key);
  while (parent !== null && !visited.has(parent)) {
    visited.add(parent);
    // Exclusion wins at one identity; a nearer inclusion restores a branch.
    if (excluded.has(parent)) return false;
    if (included.has(parent)) return true;
    parent = parentOf(parent);
  }
  return selectedByDefault;
}

/**
 * Selects or clears each key with everything below it. A key below another of them adds nothing,
 * and only what differs from the nearest explicit ancestor stays a rule of its own.
 */
export function selectSubtrees(
  keys: readonly string[],
  selected: boolean,
  included: ReadonlySet<string>,
  excluded: ReadonlySet<string>,
  parentOf: (key: string) => string | null,
  selectedByDefault = false,
): { included: Set<string>; excluded: Set<string> } {
  const next = { included: new Set(included), excluded: new Set(excluded) };
  const roots = new Set(keys), none = new Set<string>();
  const covered = (key: string) => inheritedSelection(key, roots, none, parentOf);
  for (const rules of [next.included, next.excluded]) {
    for (const key of rules) if (covered(key)) rules.delete(key);
  }
  for (const key of roots) {
    if (covered(key)) continue;
    const inherited = inheritedSelection(key, next.included, next.excluded, parentOf, selectedByDefault);
    next.included.delete(key);
    next.excluded.delete(key);
    if (selected !== inherited) (selected ? next.included : next.excluded).add(key);
  }
  return next;
}

export interface SelectionSize { count: number; bytes: number; }

/** Count rule transitions, not expanded files. Nested exclusions are not
 * subtracted twice, and explicit re-inclusions add only their own subtree.
 */
export function projectSelection(
  included: ReadonlySet<string>,
  excluded: ReadonlySet<string>,
  parentOf: (key: string) => string | null,
  sizeOf: (key: string) => number | SelectionSize,
  selectedByDefault = false,
  totalCount = 0,
) {
  let count = selectedByDefault ? totalCount : 0;
  let byteDelta = 0n;
  const descendantDeltas = new Map<string, number>();
  for (const key of new Set([...included, ...excluded])) {
    const inherited = inheritedSelection(key, included, excluded, parentOf, selectedByDefault);
    const selected = included.has(key) && !excluded.has(key);
    if (selected === inherited) continue;
    const size = sizeOf(key);
    const delta = (selected ? 1 : -1) * (typeof size === 'number' ? size : size.count);
    count += delta;
    if (typeof size !== 'number') byteDelta += selected ? BigInt(size.bytes) : -BigInt(size.bytes);
    const visited = new Set<string>([key]);
    let parent = parentOf(key);
    while (parent !== null && !visited.has(parent)) {
      visited.add(parent);
      descendantDeltas.set(parent, (descendantDeltas.get(parent) ?? 0) + delta);
      parent = parentOf(parent);
    }
  }
  function subtreeCount(key: string): number {
    const selected = !excluded.has(key) && (included.has(key)
      || inheritedSelection(key, included, excluded, parentOf, selectedByDefault));
    const size = selected ? sizeOf(key) : 0;
    return (typeof size === 'number' ? size : size.count) + (descendantDeltas.get(key) ?? 0);
  }
  return { total: count, byteDelta, subtreeCount };
}
