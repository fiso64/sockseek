<script lang="ts">
  import { matchedText, matchedPath, matchedFileName } from '../MatchedText.svelte';
  import { fileTypeMark } from './FileTypeMark.svelte';
  import type { Snippet } from 'svelte';
  import Icon from '../Icon.svelte';
  import LockedIndicator from '../LockedIndicator.svelte';
  import TransferStateLabel, { openTransferDetails } from './TransferStateLabel.svelte';
  import TransferRate from './TransferRate.svelte';
  import TransferItemActionButton from './TransferItemActionButton.svelte';
  import RelativeTime from '../RelativeTime.svelte';
  import { contextMenu, copyEntry, type MenuEntries } from '../../lib/menu.svelte';
  import { folderItemIconPaths } from '../../app/icons';
  import type { FolderItemFile, TransferPresentation } from '../../domains/presentation/items';
  import { audioSummary, basename, formatBytes, formatLength, isBusyTransfer, isTerminalTransfer, folderNameStart, nextSourceJob } from '../../domains/presentation/items';
  import { buildFolderTreeRows, type FolderTreeNode } from '../../domains/presentation/folder-tree';
  import { fileTypeMark as typeMark } from '../../domains/presentation/file-types';

  /** A folder inside the card. Its files are the loaded ones that can be selected. */
  interface CardSubfolder {
    relativePath: string;
    fileIds: string[];
    selected: boolean;
    select: (selected: boolean) => void;
  }

  interface Props {
    highlight?: RegExp;
    path: string;
    sizeBytes: number | null;
    files: FolderItemFile[];
    totalFileCount?: number | null;
    /** Audio files among the counted files, where the folder is shown as an album. Replaces the file count; the rest show as other. */
    trackCount?: number | null;
    filesComplete?: boolean;
    /** Totals of the subfolders the loaded files end inside. Given these, every other subfolder is complete. */
    partialSubfolders?: readonly { relativePath: string; fileCount: number | string; size: number | string }[] | null;
    fileLayout?: 'sections' | 'tree';
    dataStateLabel?: string;
    contentsState?: 'partial' | 'retrieving' | 'complete' | 'failed';
    locked?: boolean;
    selected?: boolean;
    partial?: boolean;
    preferred?: boolean;
    selectable?: boolean;
    keyboardKey?: string;
    /** One of a long list: not laid out while outside the viewport. */
    skipOffscreen?: boolean;
    keyboardChildren?: boolean;
    transfer?: TransferPresentation;
    selectedFileIds?: Set<string>;
    /** Shown left of the folder state label. */
    retry?: Snippet;
    actions?: Snippet;
    fileActions?: Snippet<[FolderItemFile]>;
    /** Retries a failed file; its button sits left of the file state label. */
    onretryfile?: (file: FolderItemFile) => void;
    actionsDisabled?: boolean;
    /** The card's context menu, and that of each file in it. */
    menu?: () => MenuEntries;
    fileMenu?: (file: FolderItemFile) => MenuEntries;
    /** That of a folder inside the card, by its path on the peer where the files tell it. */
    folderMenu?: (remotePath: string | undefined, folder: CardSubfolder) => MenuEntries;
    onselectall?: (selected: boolean) => void;
    onselectfiles?: (files: FolderItemFile[], selected: boolean) => void;
    onselectfolder?: (relativePath: string, selected: boolean) => void;
    isfolderselected?: (relativePath: string) => boolean;
    /** Files the results filter hides, by folder; the card itself is ''. A folder's second click adds them. */
    filteredOut?: {
      within: (relativePath: string) => boolean;
      selected: (relativePath: string) => boolean;
      include: (relativePath: string) => void;
    };
    onloadfullcontents?: () => void;
    onloadmorefiles?: () => void;
    loadingMoreFiles?: boolean;
    loadMoreLabel?: string;
  }

  let {
    highlight,
    path,
    sizeBytes,
    files,
    totalFileCount = files.length,
    trackCount = null,
    filesComplete = true,
    partialSubfolders,
    fileLayout = 'sections',
    dataStateLabel,
    contentsState,
    locked = false,
    selected = false,
    partial = false,
    preferred = false,
    selectable = false,
    keyboardKey,
    skipOffscreen = false,
    keyboardChildren = Boolean(keyboardKey),
    transfer,
    selectedFileIds = new Set<string>(),
    retry,
    actions,
    fileActions,
    onretryfile,
    actionsDisabled = false,
    menu,
    fileMenu,
    folderMenu,
    onselectall,
    onselectfiles,
    onselectfolder,
    isfolderselected,
    filteredOut,
    onloadfullcontents,
    onloadmorefiles,
    loadingMoreFiles = false,
    loadMoreLabel = 'Load more',
  }: Props = $props();

  function includesFilteredOut(relativePath: string, checked: boolean): boolean {
    return checked && Boolean(filteredOut?.within(relativePath) && filteredOut.selected(relativePath));
  }
  function folderTitle(relativePath: string, checked: boolean): string | undefined {
    if (!filteredOut?.within(relativePath)) return undefined;
    if (!checked) return 'Select matching files';
    return filteredOut.selected(relativePath) ? 'Includes files hidden by the filter. Click to deselect.'
      : 'Matching files selected. Click again to include files hidden by the filter.';
  }
  /** Nothing, the matching files, then also the files the filter hides. */
  function toggleFolder(relativePath: string, checked: boolean, toggle: (selected: boolean) => void): void {
    if (checked && filteredOut?.within(relativePath) && !filteredOut.selected(relativePath)) filteredOut.include(relativePath);
    else toggle(!checked);
  }

  // Transfer rows are separate grids; these counts give them the same columns (items.css).
  let transferColumns = $derived.by(() => {
    if (!transfer) return undefined;
    let audio = 0, length = 0, size = 2, twoActions = false;
    for (const file of files) {
      if (file.audio) {
        audio = Math.max(audio, audioSummary(file.audio).length);
        length = Math.max(length, formatLength(file.audio.lengthSeconds).length);
      }
      if (!file.sizeUnknown) size = Math.max(size, formatBytes(file.sizeBytes).length);
      twoActions ||= Boolean((onretryfile && file.transfer?.record?.status.canRetry) || nextSourceJob(file.transfer, 'song'));
    }
    return { audio, length, size, twoActions };
  });
  // A job's heading carries its state label, which a press anywhere on the heading opens.
  let summaryOpensDetails = $derived(Boolean(transfer?.job) && !(selectable && !locked));
  let activeTransfer = $derived(transfer && !isTerminalTransfer(transfer) ? transfer : undefined);
  let transferDirectionClass = $derived(transfer?.direction ? `transfer-${transfer.direction}` : '');

  // A file's menu starts with the details its state label opens.
  function fileEntries(file: FolderItemFile, target: Element): MenuEntries {
    const label = file.transfer ? target.closest('.folder-file-row')?.querySelector<HTMLButtonElement>('.status-label') : null;
    return [label && { label: 'Details', testId: 'menu-transfer-details', onselect: () => label.click() }, ...(fileMenu?.(file) ?? [])];
  }

  // A transfer moving bytes shows its percentage in place of its state.
  function movesBytes(value: TransferPresentation): boolean {
    return value.tone === 'active' && !isBusyTransfer(value) && value.progressPercent !== undefined;
  }

  function showsInlineTransferProgress(value: TransferPresentation): boolean {
    // A file re-queued after an interrupted attempt keeps its bytes: show them.
    return value.progressPercent !== undefined && !isTerminalTransfer(value)
      && (value.tone !== 'queued' || value.progressPercent > 0);
  }

  function fileTransferProgressText(value: TransferPresentation): string {
    return value.progressPercent === undefined ? '' : `${Math.round(value.progressPercent)}%`;
  }

  // While nothing moves, say which attempt waits and how much it kept.
  // Explanations belong to the state label's details dialog, not beside it.
  function fileTransferWaiting(value: TransferPresentation, kept: boolean): string {
    return [value.attempt ? `attempt ${value.attempt}` : '', kept ? fileTransferProgressText(value) : ''].filter(Boolean).join(' · ');
  }

  /** A folder's path on the peer: that of a file in it, less what lies below the folder. */
  function subfolderRemotePath(node: FolderTreeNode): string | undefined {
    let holder = node;
    while (!holder.files.length) {
      const [next] = holder.folders.values();
      if (!next) return undefined;
      holder = next;
    }
    const { file } = holder.files[0]!;
    const remote = file.transfer?.record?.identity.filename ?? file.transfer?.target?.filename ?? file.sourcePath;
    if (!remote) return undefined;
    const parts = (path: string) => path.split(/[\\/]+/).filter(Boolean).length;
    let end = remote.length;
    for (let below = parts(file.relativePath) - parts(node.relativePath); below > 0 && end > 0; below--)
      end = Math.max(remote.lastIndexOf('\\', end - 1), remote.lastIndexOf('/', end - 1));
    return end > 0 ? remote.slice(0, end) : undefined;
  }

  function subfolderFiles(node: FolderTreeNode, into: FolderItemFile[] = []): FolderItemFile[] {
    for (const { file } of node.files) if (!file.locked) into.push(file);
    for (const child of node.folders.values()) subfolderFiles(child, into);
    return into;
  }

  // Without path-level selection, a subfolder selects its loaded files at once.
  function selectSubfolder(node: FolderTreeNode, checked: boolean): void {
    if (onselectfolder) onselectfolder(node.relativePath, checked);
    else onselectfiles?.(subfolderFiles(node).filter(file => selectedFileIds.has(file.id) !== checked), checked);
  }

  let subfoldersKnown = $derived(filesComplete || partialSubfolders != null);
  function subfolderTotals(node: FolderTreeNode): { fileCount: number; sizeBytes: number } {
    const total = filesComplete ? undefined : partialSubfolders?.find(folder => folder.relativePath === node.relativePath);
    return total ? { fileCount: Number(total.fileCount), sizeBytes: Number(total.size) } : node;
  }

  function subfolderSizeTitle(node: FolderTreeNode): string | undefined {
    if (!subfoldersKnown) return node.unknownSizeCount > 0
      ? 'Known size of loaded files; some sizes are unreported and more files may exist.'
      : 'Known size of loaded files; more files may exist.';
    return node.unknownSizeCount > 0 ? 'Total known file size; unreported sizes are excluded.' : undefined;
  }
</script>


{#snippet rowIcon(name: keyof typeof folderItemIconPaths)}
  <svg
    class="app-icon folder-row-icon" aria-hidden="true"
    viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"
  >
    <path d={folderItemIconPaths[name]} />
  </svg>
{/snippet}

{#snippet folderIdentity()}
  <div class="folder-heading-copy">
    <div class="folder-heading-identity">
      <strong class="folder-heading-path" class:folder-transfer-path={Boolean(transfer)} title={path}>
        <bdi dir="ltr">{@render matchedPath(path, highlight, folderNameStart(path), Boolean(transfer))}</bdi>
      </strong>
    </div>
    <!-- A one-file folder's row already shows its size; keep only the age.
         While the folder transfers, speed and time left lead the right-aligned
         details, where only their own start moves, and the percentage ends them. -->
    {#if totalFileCount !== 1 || transfer?.createdAt || activeTransfer}
      <div class="folder-heading-meta">
        {#if activeTransfer?.speed || activeTransfer?.eta}<span class="folder-heading-rate"><TransferRate speed={activeTransfer.speed} eta={activeTransfer.eta} /></span>{/if}
        {#if totalFileCount !== 1}
          {#if trackCount != null}
            <span class="folder-file-count"><strong>{trackCount}</strong> {trackCount === 1 ? 'track' : 'tracks'}</span>
            {#if totalFileCount != null && totalFileCount > trackCount}<span class="folder-file-count"><strong>{totalFileCount - trackCount}</strong> other</span>{/if}
          {:else}
            <span class="folder-file-count" class:folder-transfer-file-count={Boolean(transfer)}><strong>{transfer && !filesComplete ? `${files.length}/${totalFileCount ?? '?'}` : totalFileCount ?? '—'}</strong> files</span>
          {/if}
          <span class="folder-heading-size" title="Total known file size; unreported sizes are excluded.">{sizeBytes == null ? '—' : formatBytes(sizeBytes)}</span>
        {/if}
        {#if transfer?.createdAt}<span class="folder-transfer-age"><RelativeTime timestamp={transfer.createdAt} lowercase /></span>{/if}
        {#if activeTransfer?.progressPercent !== undefined}<strong class="folder-heading-percent">{Math.round(activeTransfer.progressPercent)}%</strong>{/if}
      </div>
    {/if}
  </div>
{/snippet}

{#snippet contentsControl()}
  {#if contentsState}
    <div class="folder-contents-control-slot">
      {#if contentsState === 'partial' || contentsState === 'failed'}
        <button
          type="button"
          class:failed={contentsState === 'failed'}
          class="button icon-button small folder-load-contents-button"
          aria-label={contentsState === 'failed' ? 'Retry loading all files in this folder' : 'Load all files in this folder'}
          title={contentsState === 'failed'
            ? 'Folder retrieval failed. Try again.'
            : 'Load all files in this folder in case the search omitted any.'}
          onclick={() => onloadfullcontents?.()}
        ><Icon name="search" /></button>
      {:else if contentsState === 'retrieving'}
        <span class="folder-contents-state retrieving" aria-label="Loading all files in this folder" title="Loading all files in this folder…"><i></i></span>
      {:else}
        <span class="folder-contents-state complete" aria-label="Full folder loaded" title="Full folder loaded"><Icon name="check" /></span>
      {/if}
    </div>
  {/if}
{/snippet}

<article
  class="surface-card item-card result-card folder-result-block folder-item-card"
  class:skip-offscreen={skipOffscreen}
  style:--files={skipOffscreen ? files.length : undefined}
  class:locked
  class:selected={selected && !locked}
  class:partial={partial && !locked}
  class:preferred
  data-keyboard-item={keyboardKey}
  data-range-disabled={locked || undefined}
  tabindex="-1"
  class:selectable={selectable && !locked}
  class:tree-layout={fileLayout === 'tree'}
  class:transfer-card={Boolean(transfer)}
  use:contextMenu={() => menu?.() ?? []}
>
  <!-- A tap on a job's heading opens the job's details, as its status label does; the label stays the keyboard path. -->
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
  <div class="folder-item-summary folder-result-summary" class:folder-transfer-summary={Boolean(transfer)} class:opens-details={summaryOpensDetails}
    onclick={summaryOpensDetails ? openTransferDetails : undefined}>
    <div class="folder-heading-primary">
      {#if selectable && !locked}
        <label class="folder-summary-select-target clickable" data-range-toggle title={folderTitle('', selected)}>
          <input
            type="checkbox"
            class:check-all={includesFilteredOut('', selected)}
            checked={selected}
            aria-label={`Select all files in ${basename(path)}`}
            indeterminate={partial}
            onchange={(event) => {
              event.currentTarget.checked = selected;
              event.currentTarget.indeterminate = partial;
              toggleFolder('', selected, (checked) => onselectall?.(checked));
            }}
          />
          {@render folderIdentity()}
        </label>
      {:else}
        <div class="folder-summary-select-target" class:nonselectable={!locked}>
          {#if locked}<LockedIndicator />{/if}
          {@render folderIdentity()}
        </div>
      {/if}
      <div class="folder-heading-actions">
        {@render contentsControl()}
        {#if retry}<span class="item-card-action">{@render retry()}</span>{/if}
        {#if transfer?.job}<TransferStateLabel {transfer} {path} {sizeBytes} {files} {filesComplete} />{/if}
        {#if actions}<span class="item-card-action">{@render actions()}</span>{/if}
      </div>
    </div>
    {#if dataStateLabel}
      <div class="item-data-state">{dataStateLabel}</div>
    {/if}
    <!-- The rule under the heading fills, so the card keeps its height. -->
    {#if transfer && !isTerminalTransfer(transfer) && transfer.progressPercent !== undefined}
      <span class={`progress-track folder-heading-progress ${transfer.tone ?? ''} ${transferDirectionClass}`} aria-label={`${transfer.progressPercent.toFixed(0)}% complete`}>
        <i style={`width:${transfer.progressPercent}%`}></i>
      </span>
    {/if}
  </div>

  <div class="folder-files-table" class:transfer-files={Boolean(transfer)}
    class:has-audio={Boolean(transferColumns?.audio)} class:has-file-actions={Boolean(transfer && fileActions)} class:has-two-actions={transferColumns?.twoActions}
    style:--transfer-audio-ch={transferColumns?.audio} style:--transfer-length-ch={transferColumns?.length} style:--transfer-size-ch={transferColumns?.size}>
    {#each buildFolderTreeRows(files, selectedFileIds, fileLayout) as row (row.key)}
      {#if row.kind === 'folder'}
        {@const totals = subfolderTotals(row.node)}
        {@const rowSelected = isfolderselected
          ? isfolderselected(row.relativePath) && row.node.selectedCount === row.node.selectableFileCount
          : row.node.selectableFileCount > 0 && row.node.selectedCount === row.node.selectableFileCount}
        {@const rowPartial = row.node.selectedCount > 0 && (row.node.selectedCount < row.node.selectableFileCount || !rowSelected)}
        {@const selectableFolder = selectable && Boolean(onselectfolder || onselectfiles) && row.node.selectableFileCount > 0}
        {@const toggle = () => toggleFolder(row.relativePath, rowSelected, (checked) => selectSubfolder(row.node, checked))}
        <svelte:element
          this={selectableFolder ? 'label' : 'div'}
          data-keyboard-item={keyboardChildren && fileLayout === 'tree' ? row.relativePath : undefined}
          data-range-toggle={selectableFolder || undefined}
          data-selection-folder={keyboardChildren && fileLayout === 'tree' || undefined}
          data-range-disabled={row.node.selectableFileCount === 0 || undefined}
          tabindex={keyboardChildren && fileLayout === 'tree' ? -1 : undefined}
          title={selectableFolder ? folderTitle(row.relativePath, rowSelected) : undefined}
          class="folder-subfolder-row"
          class:clickable={selectableFolder}
          use:contextMenu={() => folderMenu?.(subfolderRemotePath(row.node), {
            relativePath: row.relativePath,
            fileIds: subfolderFiles(row.node).map(file => file.id),
            selected: rowSelected,
            select: (checked) => selectSubfolder(row.node, checked),
          }) ?? [
            selectableFolder && { label: rowSelected ? 'Deselect' : 'Select', onselect: toggle },
            '-',
            copyEntry('Copy path', row.relativePath),
          ]}
        >
          {#if row.node.selectableFileCount === 0}
            <LockedIndicator />
          {:else if selectableFolder}
            <input
              type="checkbox"
              class:check-all={includesFilteredOut(row.relativePath, rowSelected)}
              checked={rowSelected}
              aria-label={`Select all matching files in ${row.name}`}
              indeterminate={rowPartial}
              onchange={(event) => {
                event.currentTarget.checked = rowSelected;
                event.currentTarget.indeterminate = rowPartial;
                toggle();
              }}
            />
          {:else}
            {@render rowIcon('folder')}
          {/if}
          <strong class="folder-subfolder-path" title={row.relativePath} style:--folder-tree-depth={row.depth || undefined}>
            {#if selectableFolder || row.node.selectableFileCount === 0}{@render rowIcon('folder')}{/if}
            <span>{#if highlight}{@render matchedText(row.relativePath, highlight, row.relativePath.length - row.name.length)}{:else}{row.name}{/if}</span>
          </strong>
          <span class="folder-subfolder-count" title={subfoldersKnown ? undefined : 'Not all files in this folder are loaded.'}>{totals.fileCount}{subfoldersKnown ? '' : '+'} {subfoldersKnown && totals.fileCount === 1 ? 'file' : 'files'}</span>
          <span class="folder-subfolder-size" title={subfolderSizeTitle(row.node)}>{totals.sizeBytes === 0 && row.node.unknownSizeCount > 0 ? '—' : formatBytes(totals.sizeBytes)}</span>
        </svelte:element>
      {:else}
        {@const file = row.file}
        {@const matchPath = highlight && file.sourcePath?.endsWith(row.displayName) ? file.sourcePath : row.displayName}
        {@const fileDirectionClass = file.transfer?.direction ? `transfer-${file.transfer.direction}` : ''}
        {@const canRetry = Boolean(onretryfile && file.transfer?.record?.status.canRetry)}
        {@const mark = typeMark({ filename: row.displayName, hasAudioMetadata: Boolean(file.audio) })}
        {#snippet dialogActions()}{@render fileActions?.(file)}{/snippet}
        <!-- A tap on a transfer row opens its details, as the status label does; the label stays the keyboard path. -->
        <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
        <svelte:element
          onclick={file.transfer && !(selectable && !file.locked) ? openTransferDetails : undefined}
          class:opens-details={file.transfer && !(selectable && !file.locked)}
          this={selectable && !file.locked ? 'label' : 'div'}
          class:locked={file.locked}
          class:has-transfer={Boolean(file.transfer)}
          class:has-audio={Boolean(file.audio)}
          data-keyboard-item={keyboardChildren ? file.id : undefined}
          data-range-toggle={selectable && !file.locked || undefined}
          data-range-disabled={file.locked || undefined}
          tabindex={keyboardChildren ? -1 : undefined}
          class="folder-file-row"
          use:contextMenu={(target) => fileEntries(file, target)}
        >
          {#if file.locked}
            <LockedIndicator />
          {:else if selectable}
            <input
              type="checkbox"
              checked={selectedFileIds.has(file.id)}
              onchange={(event) => onselectfiles?.([file], (event.currentTarget as HTMLInputElement).checked)}
            />
          {:else}
            {@render fileTypeMark(mark, 'folder-row-icon')}
          {/if}
          <span class="folder-file-path" title={file.sourcePath ?? file.relativePath} style:--folder-tree-depth={row.depth || undefined}>
            {#if selectable || file.locked}{@render fileTypeMark(mark, 'folder-row-icon')}{/if}
            <strong><bdi dir="ltr">{@render matchedFileName(matchPath, highlight, matchPath.length - row.displayName.length)}</bdi></strong>
          </span>
          {#if file.audio}
            <span class="folder-file-audio">{audioSummary(file.audio)}</span>
            <span class="folder-file-length">{formatLength(file.audio.lengthSeconds)}</span>
          {/if}
          <span class="folder-file-size" title={file.sizeUnknown ? 'File size is unknown' : undefined}>{file.sizeUnknown ? '—' : formatBytes(file.sizeBytes)}</span>
          {#if file.transfer}
            {@const moving = movesBytes(file.transfer)}
            {@const showProgress = showsInlineTransferProgress(file.transfer)}
            {@const waiting = moving ? '' : fileTransferWaiting(file.transfer, showProgress)}
            <!-- Words on the row's centre line, the state last; the bar hangs below them. -->
            <span class="folder-file-transfer-strip" class:moving>
              {#if moving && (file.transfer.speed || file.transfer.eta)}
                <small class="folder-file-transfer-detail"><TransferRate speed={file.transfer.speed} eta={file.transfer.eta} /></small>
              {:else if waiting}
                <small class="folder-file-transfer-detail" class:attempt={Boolean(file.transfer.attempt)} title={waiting}>{waiting}</small>
              {/if}
              <!-- One label across states, so its open details dialog survives a state change. -->
              <TransferStateLabel transfer={file.transfer} path={file.sourcePath ?? file.relativePath}
                sizeBytes={file.sizeUnknown ? null : file.sizeBytes} percent={moving ? fileTransferProgressText(file.transfer) : undefined}
                class="folder-file-state" actions={fileActions ? dialogActions : undefined} />
              {#if showProgress}
                <span
                  class={`progress-track folder-file-progress ${file.transfer.tone ?? ''} ${fileDirectionClass}`}
                  aria-label={`${file.transfer.progressPercent?.toFixed(0)}% complete`}
                >
                  <i style={`width:${file.transfer.progressPercent}%`}></i>
                </span>
              {/if}
            </span>
          {/if}
          <!-- Retry sits with the row's actions, under the folder's own retry. -->
          {#if fileActions || canRetry}
            <span class="folder-file-action">
              {#if canRetry}<TransferItemActionButton kind="retry" label={`Retry ${file.relativePath}`} disabled={actionsDisabled} onclick={() => onretryfile!(file)} />{/if}
              {@render fileActions?.(file)}
            </span>
          {/if}
        </svelte:element>
      {/if}
    {/each}
    {#if onloadmorefiles && !filesComplete}
      <button type="button" class="folder-load-more-row" disabled={loadingMoreFiles} onclick={onloadmorefiles}>{loadingMoreFiles ? 'Loading…' : loadMoreLabel}</button>
    {/if}
  </div>
</article>
