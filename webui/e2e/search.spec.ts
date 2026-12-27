import { test, expect, selectByDragging, jobRequest, chooseSearchMode, openJobSetting, failedRead } from './fixtures';
import type { Page, Request } from '@playwright/test';
import { readFile, stat } from 'node:fs/promises';
import { basename, dirname, join, win32 } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Schema } from '../src/api/types';

test('Album Groups keeps the artist meaning when switching input layouts', async ({ page }) => {
  await page.goto('/overview');
  await chooseSearchMode(page, 'Album Groups');
  const input = page.locator('#global-search-simple');
  await input.fill('Casiopea');
  await page.getByRole('button', { name: 'split', exact: true }).click();
  await expect(page.locator('#global-search-artist')).toHaveValue('Casiopea');
  await page.locator('#global-search-artist').fill('');
  await page.locator('#global-search-title').fill('Take Me');
  await expect(page.getByRole('button', { name: 'merge', exact: true })).toBeDisabled();
  await page.locator('#global-search-artist').press('Backspace');
  await expect(page.locator('#global-search-title')).toHaveValue('Take Me');
  await page.locator('#global-search-artist').fill('Casiopea');
  await page.locator('#global-search-title').fill('');
  await page.getByRole('button', { name: 'merge', exact: true }).click();
  await expect(input).toHaveValue('Casiopea');
  const request = page.waitForRequest(req => new URL(req.url()).pathname === '/api/jobs' && req.method() === 'POST');
  await input.press('Enter');
  expect((await request).postDataJSON().job.albumQuery).toMatchObject({ artist: 'Casiopea', album: null });
});

async function chooseFileSearch(page: Page): Promise<void> {
  await chooseSearchMode(page, 'File Search');
}

async function sortWithoutCreatingView(page: Page, value: string, order: Schema<'SearchViewSortOrder'>) {
  let creates = 0;
  const observe = (request: Request) => {
    if (request.method() === 'POST' && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(request.url()).pathname)) creates++;
  };
  page.on('request', observe);
  try {
    const sorted = page.waitForResponse(response => {
      const url = new URL(response.url());
      return response.request().method() === 'GET' && /\/api\/search-views\/[^/]+\/(files|directories)$/.test(url.pathname)
        && url.searchParams.get('sortOrder') === order;
    });
    // Narrow layouts sort from the compact control inside the filter bar.
    await page.getByLabel(/^Sort( results)?$/).filter({ visible: true }).selectOption(value);
    const response = await sorted;
    expect(response.ok(), await response.text()).toBe(true);
    await expect(page.locator('.result-refinement-status')).toHaveCount(0);
    expect(creates, 'Ordering must read existing projected facts.').toBe(0);
    return response;
  } finally { page.off('request', observe); }
}

  test('downloads bare filenames without browsing an invented directory', async ({ page, daemon }) => {
    await daemon.command('bare-filename-search');
    await daemon.command('hold-download');
    await page.goto('/jobs');
    await chooseSearchMode(page, 'File Search');
    await page.locator('#global-search-simple').fill('Bare');
    const creation = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
      && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname));
    await page.locator('#global-search-simple').press('Enter');
    const view = await (await creation).json() as Schema<'SearchViewSummaryDto'>;

      const folder = page.locator('.folder-item-card').filter({ hasText: 'Files without a folder' }).first();
      await expect(folder.locator('.folder-file-row')).toHaveCount(2);
      await expect(page.locator('.search-results-summary')).toContainText('4 groups');
      await expect(folder.getByRole('button', { name: 'Load all files in this folder', exact: true })).toHaveCount(0);
      const summaryResponse = await page.request.get(`/api/search-views/${view.viewId}`);
      const summary = await summaryResponse.json() as Schema<'SearchViewSummaryDto'>;
      const pageResponse = await page.request.get(`/api/search-views/${view.viewId}/directories?revision=${summary.revision}&limit=100`);
      const directories = await pageResponse.json() as Schema<'SearchViewPageDtoOfSearchViewDirectoryDto'>;
      const bare = directories.items.find(item => item.folderPath === '')!;
      const retrieval = await page.request.post(`/api/search-views/${view.viewId}/directories/retrieve`, { data: {
        revision: summary.revision, directory: { ref: bare.ref, username: bare.username, folderPath: bare.folderPath }, idempotencyKey: randomUUID(),
      } satisfies Schema<'RetrieveSearchViewDirectoryRequestDto'> });
      expect(retrieval.status(), await retrieval.text()).toBe(400);
      const settings = page.waitForResponse(response => response.request().method() === 'POST'
        && new URL(response.url()).pathname.endsWith('/selection-settings'));
      // The folder must be in view already: scrolling to it would close its menu.
      await page.setViewportSize({ width: 1280, height: 1100 });
      await folder.getByText('Files without a folder', { exact: true }).click({ button: 'right' });
      await page.getByTestId('download-with-options').click();
      expect((await settings).ok()).toBe(true);
      await page.getByRole('button', { name: 'Profiles', exact: true }).click();
  await page.getByRole('checkbox', { name: 'download-preset', exact: true }).check();
  await page.getByRole('button', { name: 'Profiles', exact: true }).click();
      await expect(page.getByRole('checkbox', { name: 'Skip existing downloads', exact: true })).not.toBeChecked();

    const commit = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
      && /\/api\/search-views\/[^/]+\/commit$/.test(new URL(response.url()).pathname));
    await page.getByRole('button', { name: 'Download 1', exact: true }).click();
    const commitResponse = await commit;
    expect(commitResponse.request().postDataJSON().options.profileNames).toEqual(['download-preset']);
    const receipt = await commitResponse.json() as Schema<'CommitSearchViewSelectionResponseDto'>;
    expect(Number(receipt.submittedCount)).toBe(1);
    expect(Number(receipt.rejectedCount)).toBe(0);
    // What was downloaded is no longer selected, and its options close with it.
    await expect(page.locator('.folder-item-card input[type=checkbox]:checked')).toHaveCount(0);
    await expect(page.locator('.floating-download-options-popover')).toHaveCount(0);
    // One job opens directly, and leads back to the search it was chosen from.
    await page.getByTestId('open-download-job').click();
    await expect(page).toHaveURL(new RegExp(`/jobs/${receipt.jobId}`));
    await page.getByTestId('detail-back').click();
    await expect(page.locator('.search-results-heading')).toBeVisible();
    await expect(page).toHaveURL(new RegExp(`/jobs/${view.sourceJobId}`));
    await expect(page.locator('[data-page="searches"]')).toHaveAttribute('aria-current', 'page');
    await page.goBack();
    const sourceRow = page.locator('.job-related-section').getByTestId('job-row');
    await expect(sourceRow).toHaveAttribute('data-job-kind', 'Search');
    await expect(sourceRow.getByTestId('job-stats')).toContainText('file');
    await expect(page.locator('.job-detail-meta').getByRole('button', { name: 'Open source job', exact: true })).toHaveCount(0);
    const downloadJobUrl = page.url();
    // The job's page stays while the search loads; no list shows in between.
    const viewRoute = '**/api/jobs/*/search-views';
    let release = () => {};
    const released = new Promise<void>(resolve => (release = resolve));
    await page.route(viewRoute, async route => { await released; await route.continue(); });
    const requested = page.waitForRequest(viewRoute);
    await sourceRow.getByTestId('job-open').click();
    await requested;
    await expect(page.locator('.automatic-job-detail')).toBeVisible();
    release();
    await expect(page.locator('.search-results-heading')).toBeVisible();
    await page.unroute(viewRoute);
    await expect(page).toHaveURL(new RegExp(`/jobs/${view.sourceJobId}`));
    await page.goBack();
    await expect(sourceRow).toBeVisible();
    const source = await (await page.request.get(`/api/jobs/${view.sourceJobId}`)).json() as Schema<'JobDetailDto'>;
    if (source.summary.lifecycle.lifecycleState !== 'Terminal') await daemon.command(`wait-job-complete:${view.sourceJobId}`);
    expect(source.summary.display.submissionId).toBeTruthy();
    const reads: string[] = [];
    page.on('request', request => {
      if (request.method() === 'GET' && new URL(request.url()).pathname === `/api/jobs/${view.sourceJobId}`) reads.push(request.url());
    });
    const deleteUrl = `/api/submissions/${source.summary.display.submissionId}`;
    const deletion = await page.request.delete(deleteUrl);
    expect(deletion.status()).toBe(204);
    await expect(sourceRow).toHaveCount(0);
    expect(page.url()).toBe(downloadJobUrl);
    expect(reads).toEqual([]);
    await page.reload();
    await expect(page.locator('.job-detail-heading')).toBeVisible();
    await expect(sourceRow).toHaveCount(0);
    await daemon.command('release-download');
    await page.goto('/downloads');
    const file = page.locator('.folder-item-card').filter({ hasText: 'Artist - Bare.flac' });
    await expect(file).toHaveCount(1);
    await expect(file.locator('.folder-file-row')).toHaveCount(1);
    await expect(file.getByRole('button', { name: 'Complete', exact: true })).toBeVisible();
    const response = await page.request.get('/api/transfers?direction=Download');
    expect(response.ok(), await response.text()).toBe(true);
    const transfers = (await response.json() as Schema<'TransferTimelinePageDto'>).items;
    expect(transfers).toHaveLength(1);
    expect(transfers[0]!.identity.filename).toBe('Artist - Bare.flac');
    const output = transfers[0]!.status.localPath!;
    expect(basename(dirname(output))).toBe('downloads');
    expect((await stat(output)).size).toBe(128);
    await daemon.command('report-peer-browses');
    expect(daemon.logs().filter(line => line.startsWith('E2E_METRIC peer-browses ')).at(-1)).toBe('E2E_METRIC peer-browses count=0');
    await page.reload();
    await expect(file.getByRole('button', { name: 'Complete', exact: true })).toBeVisible();

      const jobsResponse = await page.request.get(`/api/jobs?submissionId=${receipt.submissionId}&includeAll=true&limit=100`);
      expect(jobsResponse.ok()).toBe(true);
      const jobs = (await jobsResponse.json() as Schema<'PageDtoOfJobSummaryDto'>).items;
      const directory = jobs.find(job => job.display.kind === 'RemoteDirectory')!;
      expect(directory.display.itemName).toBe('Selected files');
      await page.goto(`/jobs/${directory.jobId}`);
      await expect(page.locator('.folder-transfer-path')).toHaveText('Selected files');
      await expect(page.locator('.folder-file-row')).toHaveCount(1);
      await page.reload();
      await expect(page.locator('.folder-transfer-path')).toHaveText('Selected files');

  });

for (const surface of ['File Search', 'peer Shares'] as const) {
  for (const full of [false, true]) {
    test(`${surface} downloads ${full ? 'the full' : 'the matching'} selection from a filtered folder`, async ({ page, daemon }) => {
      const search = surface === 'File Search';
      if (search) {
        await daemon.command('directory-selection-search');
        await page.goto('/jobs');
        await chooseFileSearch(page);
        await page.locator('#global-search-simple').fill('Fixture');
        await page.locator('#global-search-simple').press('Enter');
      } else {
        // Only the root is on the first filter page. Its matching file is nested.
        await page.route('**/api/user-browses/*/search?**', route => {
          const url = new URL(route.request().url());
          url.searchParams.set('limit', '1');
          return route.continue({ url: url.toString() });
        });
        await page.goto('/shares/fixture-peer');
      }
      const filter = page.getByRole('textbox', { name: search ? 'Filter search results' : 'Filter user shares' });
      const box = page.getByRole('checkbox', { name: search ? 'Select all files in Fixture' : 'Select Fixture', exact: true });
      const download = (count: number) => page.getByRole('button', { name: `Download ${count}`, exact: true });
      const all = search ? 2 : 5;
      await expect(box).toBeVisible();
      const filtered = page.waitForResponse(r => r.ok() && (search
        ? new URL(r.url()).pathname.endsWith('/directories')
        : new URL(r.url()).searchParams.get('query') === '.txt'));
      await filter.fill('.txt');
      await filtered;
      if (search) await expect(page.locator('.folder-file-row')).toHaveCount(2);
      else await expect(page.locator('.shares-filter-count:visible')).toHaveText('5 files');
      await box.click();
      await expect(box).toHaveJSProperty('indeterminate', false);
      await expect(box).toBeChecked();
      await expect(download(all)).toBeEnabled();
      await box.click();
      await expect(box).not.toBeChecked();

      await filter.fill(search ? 'Unselected' : 'DeepOne');
      if (search) await expect(page.locator('.folder-file-row')).toHaveCount(1);
      else await expect(page.locator('.shares-filter-count:visible')).toHaveText('1 file');
      // With a filter, File Search adds the hidden files on a second click; share trees do it from the row's menu.
      const selectFull = async () => {
        if (search) return box.click();
        await page.locator('.share-tree-row.folder').filter({ has: box }).locator('[data-action="share-row-menu"]').click();
        await page.locator('[data-testid="select-full-folder"]').click();
      };
      await box.click();
      await expect(box).toHaveJSProperty('indeterminate', false);
      await expect(box).toBeChecked();
      await expect(download(1)).toBeEnabled();
      await expect(box).not.toHaveClass(/check-all/);
      if (!search) {
        await box.click();
        await expect(box).not.toBeChecked();
        await expect(download(1)).toHaveCount(0);
        await box.click();
        await expect(download(1)).toBeEnabled();
      }
      if (full) {
        await selectFull();
        await expect(box).toHaveJSProperty('indeterminate', false);
        await expect(box).toBeChecked();
        await expect(box).toHaveClass(/check-all/);
        await expect(download(all)).toBeEnabled();
        await box.click();
        await expect(box).not.toBeChecked();
        await expect(box).toHaveJSProperty('indeterminate', false);
        await box.click();
        await expect(download(1)).toBeEnabled();
        await selectFull();
      }
      const accepted = page.waitForResponse(response => response.request().method() === 'POST'
        && new URL(response.url()).pathname.endsWith(search ? '/commit' : '/downloads'));
      await download(full ? all : 1).click();
      expect((await accepted).ok()).toBe(true);
      await page.goto('/downloads');
      const expected = search ? full ? ['Selected.txt', 'Unselected.txt'] : ['Unselected.txt']
        : full ? ['Selected.txt', 'Unselected.txt', 'Nested/Nested.txt', 'Nested/Deep/DeepOne.txt', 'Nested/Deep/DeepTwo.txt']
          : ['Nested/Deep/DeepOne.txt'];
      await expect(page.getByRole('button', { name: 'Complete', exact: true })).toHaveCount(expected.length);
      const response = await page.request.get('/api/transfers?direction=Download');
      const files = (await response.json() as Schema<'TransferTimelinePageDto'>).items;
      expect(files.map(f => f.identity.filename!.replaceAll('\\', '/')).sort()).toEqual(expected.map(f => 'Fixture/' + f).sort());
      for (const file of files) {
        expect(file.status.localPath!.endsWith('/' + file.identity.filename!.replaceAll('\\', '/'))).toBe(true);
        expect(await readFile(file.status.localPath!)).toEqual(Buffer.alloc(128));
      }
      if (search) {
        await daemon.command('report-peer-browses');
        expect(daemon.logs()).toContain('E2E_METRIC peer-browses count=0');
      }
    });
  }
}

test('a filtered File Search subfolder includes filtered-out files independently of its parent', async ({ page, daemon }) => {
  await daemon.command('directory-selection-search');
  await daemon.command('staged-search');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture txt');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-file-row')).toHaveCount(2);
  await page.getByRole('button', { name: 'Load all files in this folder' }).click();
  await expect(page.locator('.folder-file-row')).toHaveCount(5);
  await daemon.command('next-search-batch');
  await daemon.command('finish-search');
  await expect(page.locator('.folder-file-row')).toHaveCount(7);
  await page.getByRole('textbox', { name: 'Filter search results' }).fill('Late');
  await expect(page.locator('.folder-file-row')).toHaveCount(2);
  const root = page.getByRole('checkbox', { name: 'Select all files in Fixture', exact: true });
  const nested = page.getByRole('checkbox', { name: 'Select all matching files in Nested', exact: true });
  const count = (n: number) => page.getByRole('button', { name: `Download ${n}`, exact: true });
  await nested.click();
  await expect(nested).toBeChecked();
  await expect(count(1)).toBeEnabled();
  await nested.click();
  await expect(nested).toBeChecked();
  await expect(nested).toHaveClass(/check-all/);
  await expect(count(4)).toBeEnabled();
  await expect(root).toBeChecked({ indeterminate: true });
  // A partly selected folder starts over with its matches.
  await root.click();
  await expect(count(2)).toBeEnabled();
  await root.click();
  await expect(root).toHaveClass(/check-all/);
  await expect(count(7)).toBeEnabled();
  await nested.click();
  await expect(count(3)).toBeEnabled();
  await nested.click();
  await expect(nested).toBeChecked();
  await expect(nested).not.toHaveClass(/check-all/);
  await expect(count(4)).toBeEnabled();
});

test('keeps previous results usable while a refinement loads and explicitly recovers a failed page', async ({ page, daemon }) => {
  await daemon.command('directory-selection-search');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-item-card')).toHaveCount(1);
  const peerGroup = page.locator('.peer-item-group').first();
  const peerHeader = peerGroup.locator('.result-peer-header');
  const toggle = peerHeader.locator('.peer-header-toggle');
  const groupBounds = (await peerGroup.boundingBox())!;
  const headerBounds = (await peerHeader.boundingBox())!;
  expect(headerBounds.width).toBeLessThan(groupBounds.width);
  await page.mouse.click(groupBounds.x + groupBounds.width - 2, headerBounds.y + headerBounds.height / 2);
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await toggle.click({ position: { x: 3, y: 3 } });
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await page.mouse.click(headerBounds.x + 3, headerBounds.y + 3);
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  const folderHeader = page.locator('.folder-summary-select-target');
  const selectFolder = folderHeader.getByRole('checkbox');
  const header = page.locator('.folder-result-summary');
  const bounds = (await header.boundingBox())!;
  // Exercise the user's hit target, including Firefox's rounded card border.
  await page.mouse.click(bounds.x + 2, bounds.y + 2);
  await expect(selectFolder).toBeChecked();
  await page.mouse.click(bounds.x + bounds.width - 2, bounds.y + bounds.height - 2);
  await expect(selectFolder).not.toBeChecked();
  await folderHeader.locator('.folder-heading-meta').click();
  await expect(selectFolder).toBeChecked();
  await folderHeader.locator('.folder-heading-meta').click();
  await expect(selectFolder).not.toBeChecked();
  await folderHeader.locator('.folder-heading-path').click();
  await expect(selectFolder).toBeChecked();
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();

  const pageRoute = '**/api/search-views/*/directories?**';
  let release!: () => void;
  const released = new Promise<void>(resolve => { release = resolve; });
  let requested!: () => void;
  const held = new Promise<void>(resolve => { requested = resolve; });
  let entered = false;
  let finish!: () => void;
  const handled = new Promise<void>(resolve => { finish = resolve; });
  await page.route(pageRoute, async route => {
    entered = true;
    requested();
    try { await released; await route.fulfill(failedRead); }
    finally { finish(); }
  });
  try {
    const filter = page.getByRole('textbox', { name: 'Filter search results' });
    await filter.fill('Unselected');
    await held;
    await expect(page.locator('.result-refinement-status')).toHaveCount(0);
    await expect(page.locator('.folder-file-row')).toHaveCount(2);
    await expect(page.locator('.search-results-summary')).toContainText('2 files');
    await expect(page.locator('.loading-indicator.blocking')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeDisabled();
    release();
    await handled;
    const unavailable = page.getByRole('alert').filter({ hasText: 'Search results could not be updated' });
    await expect(unavailable).toContainText('Previous results are still shown');
    await expect(page.locator('.folder-file-row')).toHaveCount(2);
    await expect(page.locator('.page-search > .search-results-empty')).toHaveCount(0);
    await expect(filter).toHaveValue('Unselected');
    await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeDisabled();
    await page.unroute(pageRoute);
    const replacement = page.waitForResponse(response => response.ok()
      && new URL(response.url()).pathname.endsWith('/directories'));
    await unavailable.getByRole('button', { name: 'Retry' }).click();
    const result = await (await replacement).json() as Schema<'SearchViewPageDtoOfSearchViewDirectoryDto'>;
    expect(Number(result.revision.counters.publicFileCount)).toBe(2);
    expect(Number(result.revision.counters.projectedFileCount)).toBe(1);
    await expect(unavailable).toHaveCount(0);
    await expect(page.locator('.folder-file-row')).toHaveCount(1);
    await expect(page.locator('.folder-file-row')).toContainText('Unselected.txt');
    await expect(page.locator('.search-results-summary')).toContainText('2 files');
    await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  } finally {
    release();
    if (entered) await handled;
    await page.unroute(pageRoute);
  }
});

test('applies projection-only sort and live track conditions through an all-except download', async ({ page, daemon }) => {
  await page.clock.install(); // Advance refinement debounce timers explicitly.
  await daemon.command('directory-selection-search');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-item-card')).toHaveCount(1);
  await sortWithoutCreatingView(page, 'name', 'DirectoryNameAscending');
  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  const panel = page.getByRole('region', { name: "This search's settings" });
  await panel.getByRole('button', { name: 'PDF', exact: true }).click();
  await page.clock.fastForward(350);
  await expect(page.locator('.folder-item-card')).toHaveCount(0);
  await expect(page.locator('.search-results-empty')).toContainText('2 files received, but none match the current result conditions.');
  await page.getByRole('button', { name: 'Remove PDF format' }).click();
  await page.clock.fastForward(350);
  await expect(page.locator('.folder-item-card')).toHaveCount(1);

  await page.keyboard.press('Escape');
  await daemon.command('staged-conditioned-music-search');
  let trackSubmissions = 0;
  page.on('request', request => {
    if (request.method() === 'POST' && new URL(request.url()).pathname === '/api/jobs')
      trackSubmissions++;
  });
  await chooseSearchMode(page, 'Track Search');
  await page.locator('#global-search-simple').fill('Track');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.file-item-card')).toHaveCount(2);
  await expect(page.locator('.search-results-summary .search-status-badge')).toBeVisible();
  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  // These are the daemon's resolved defaults, not a fabricated UI settings object.
  await expect(panel.getByRole('button', { name: 'AAC', exact: true })).toHaveClass(/active/);
  await expect(page.locator('.result-condition-pills')).toHaveCount(0);
  await panel.getByRole('button', { name: 'FLAC', exact: true }).click();
  await expect(page.locator('.result-condition-pills .search-condition-pill')).toHaveCount(7);
  await panel.getByTestId('search-config-reset').click();
  await expect(panel.getByRole('button', { name: 'FLAC', exact: true })).toHaveClass(/active/);
  await expect(page.locator('.result-condition-pills')).toHaveCount(0);
  await panel.getByRole('button', { name: 'Custom…', exact: true }).click();
  const required = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
    && response.request().postDataJSON()?.refinementSettings?.necessaryCond?.formats?.replace?.join(',') === 'flac');
  await panel.getByRole('textbox', { name: 'Comma-separated required formats', exact: true }).fill('flac');
  await page.clock.fastForward(350);
  expect((await required).request().postDataJSON()).not.toHaveProperty('includeFullResults');
  await expect(page.locator('.file-item-card')).toHaveCount(1);
  await panel.getByRole('button', { name: 'Ranking', exact: true }).click();
  await panel.getByRole('button', { name: 'Custom…', exact: true }).click();
  const preferred = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
    && response.request().postDataJSON()?.refinementSettings?.preferredCond?.formats?.replace?.join(',') === 'flac');
  await panel.getByRole('textbox', { name: 'Comma-separated preferred formats', exact: true }).fill('flac');
  await page.clock.fastForward(350);
  await preferred;
  // The pill of a preference that a result misses opens the closed settings on its tab, highlighted.
  await panel.getByLabel('Min bitrate kbps').fill('99999');
  await page.clock.fastForward(350);
  const preference = page.locator('.search-condition-pill.ranking [data-action="edit-condition"]').first();
  await expect(preference).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(panel).toHaveCount(0);
  await preference.click();
  await expect(panel.locator('[data-tab="ranking"] .config-highlight')).not.toHaveCount(0);
  const refined = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
    && response.request().postDataJSON()?.refinementSettings?.preferredCond?.minBitrate === 256);
  await panel.getByLabel('Min bitrate kbps').fill('256');
  await page.clock.fastForward(350);
  const refinedView = await (await refined).json() as Schema<'SearchViewSummaryDto'>;
  await page.keyboard.press('Escape');
  await expect(page.locator('.file-item-card.preferred')).toHaveCount(1);
  await expect(page.locator('.file-item-card.preferred')).toContainText('01 - Track.flac');
  const summaryResponse = await page.request.get(`/api/search-views/${refinedView.viewId}`);
  expect(summaryResponse.ok(), await summaryResponse.text()).toBe(true);
  const summary = await summaryResponse.json() as Schema<'SearchViewSummaryDto'>;
  const fullResponse = await page.request.get(`/api/search-views/${refinedView.viewId}/files?revision=${summary.revision}&limit=100`);
  expect(fullResponse.ok(), await fullResponse.text()).toBe(true);
  const full = await fullResponse.json() as Schema<'SearchViewPageDtoOfSearchViewFileDto'>;
  expect(full.items).toHaveLength(1);
  expect(full.items.some(file => file.filename.endsWith('.mp3'))).toBe(false);
  expect(full.items.find(file => file.filename.endsWith('.flac'))?.necessaryRejection).toBe('None');
  // The found track's folder can be shown as an album under the same conditions, and back.
  const pills = await page.locator('.search-condition-pill:not(.ranking)').allTextContents();
  expect(pills).not.toHaveLength(0);
  for (const [mode, shown, hidden] of [['album', '.folder-item-card', '.file-item-card'], ['track', '.file-item-card', '.folder-item-card']] as const) {
    await page.getByTestId('view-as').click();
    await page.locator(`[data-action="view-as-${mode}"]`).click();
    await expect(page).toHaveURL(new RegExp(`results=${mode}$`));
    await expect(page.locator(shown)).toHaveCount(1);
    await expect(page.locator(hidden)).toHaveCount(0);
    await expect(page.locator('.search-condition-pill:not(.ranking)')).toHaveText(pills);
  }
  const filtered = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
    && response.request().postDataJSON()?.filterText === '.FLAC');
  await page.getByRole('textbox', { name: 'Filter search results', exact: true }).fill('.FLAC');
  expect(await page.locator('.file-item-card mark').count()).toBe(0);
  await page.clock.fastForward(350);
  const filteredView = await (await filtered).json() as Schema<'SearchViewSummaryDto'>;
  await expect(page.locator('.file-item-card mark')).toHaveText(['.flac']);
  await expect(page.locator('.file-item-card')).toHaveCount(1);
  await page.getByRole('textbox', { name: 'Filter search results', exact: true }).blur();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.file-item-card')).toBeFocused();
  await page.keyboard.press('Space');
  await expect(page.getByRole('button', { name: 'Select all', exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  // A plain click on a selected row deselects it; clicking again recounts it.
  await page.locator('.file-item-card .item-size-detail').click();
  await expect(page.locator('.floating-download-action')).toHaveCount(0);
  await page.locator('.file-item-card .item-size-detail').click();
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();

  await daemon.command('next-search-batch');
  await expect(page.locator('.file-item-card')).toHaveCount(3);
  await expect(page.locator('.file-item-card.locked')).toHaveCount(1);
  await expect(page.locator('.file-item-card.locked')).toContainText('03 - Locked - Track.flac');
  const lockedTrack = page.locator('.file-item-card.locked');
  await expect(lockedTrack.getByRole('checkbox')).toHaveCount(0);
  await expect(lockedTrack.getByRole('img', { name: 'Locked', exact: true })).toBeVisible();
  await lockedTrack.focus();
  await page.keyboard.press('Space');
  await expect(lockedTrack).not.toHaveClass(/selected/);
  await expect(page.locator('.file-item-card.preferred')).toHaveCount(1);
  await expect(page.locator('.search-results-summary .search-status-badge')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  await page.getByRole('button', { name: 'Deselect all', exact: true }).click();
  await page.locator('.file-item-card:not(.locked) input[type=checkbox]').first().check();
  await page.getByRole('button', { name: 'Select all', exact: true }).click();
  await expect(lockedTrack).not.toHaveClass(/selected/);
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await daemon.command('finish-search');
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  expect(trackSubmissions).toBe(1);
  const committed = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && /\/api\/search-views\/[^/]+\/commit$/.test(new URL(response.url()).pathname));
  await page.getByRole('button', { name: 'Download 2', exact: true }).click();
  const accepted = await committed;
  expect(new URL(accepted.url()).pathname).toBe(`/api/search-views/${filteredView.viewId}/commit`);
  expect(accepted.request().postDataJSON().selection).toEqual({ mode: 'AllExcept', refs: [] });
  const receipt = await accepted.json() as Schema<'CommitSearchViewSelectionResponseDto'>;
  expect(Number(receipt.submittedCount)).toBe(2);
  expect(Number(receipt.rejectedCount)).toBe(1);
  expect(receipt.rejectionReasons).toEqual([{ reason: 'locked', count: 1 }]);
  await page.goto('/downloads');
  let files: Schema<'TransferStateDto'>[] = [];
  await expect.poll(async () => {
    const response = await page.request.get('/api/transfers?direction=Download&limit=100');
    expect(response.ok(), await response.text()).toBe(true);
    files = (await response.json() as Schema<'TransferTimelinePageDto'>).items;
    return files.map(file => `${file.identity.username}:${file.status.terminalOutcome}:${file.identity.filename}`).sort();
  }).toEqual([
    'fixture-peer:Succeeded:Music\\Artist\\Album\\01 - Track.flac',
    'second-peer:Succeeded:Music\\Artist\\Album\\02 - Track.flac',
  ]);
  for (const file of files) expect((await stat(file.status.localPath!)).size).toBe(128);
});

test.describe('live album conditions', () => {

  test('refines live album quality without dropping mixed-format members from selected late folders', async ({ page, daemon }) => {
    await page.clock.install(); // Advance refinement debounce timers explicitly.
    await daemon.command('staged-conditioned-music-search');
    let searches = 0;
    page.on('request', request => {
      if (request.method() === 'POST' && new URL(request.url()).pathname === '/api/jobs') searches++;
    });
    await page.goto('/jobs');
    await page.locator('#global-search-simple').fill('Album');
    await page.locator('#global-search-simple').press('Enter');
    await expect(page.locator('.folder-item-card')).toHaveCount(1);
    await expect(page.locator('.folder-file-row')).toHaveCount(2);
    await expect(page.locator('.search-results-summary .search-status-badge')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Filtering', exact: true })).toBeEnabled();
    await page.locator('.folder-item-card').focus();
    await page.keyboard.press('Space');
    await expect(page.locator('.folder-item-card')).toHaveClass(/selected/);
    await page.keyboard.press('Space');
    await expect(page.locator('.folder-item-card')).not.toHaveClass(/selected/);

    await page.getByRole('button', { name: 'Filtering', exact: true }).click();
    const panel = page.getByRole('region', { name: "This search's settings" });
    await panel.getByRole('button', { name: 'Custom…', exact: true }).click();
    const required = page.waitForResponse(response => response.ok()
      && response.request().method() === 'POST'
      && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
      && response.request().postDataJSON()?.refinementSettings?.necessaryCond?.formats?.replace?.join(',') === 'flac');
    await panel.getByRole('textbox', { name: 'Comma-separated required formats', exact: true }).fill('flac');
    await page.clock.fastForward(350);
    await required;
    // Album quality describes folder coverage, unlike Track Search's per-file
    // filtering. A mixed-format folder retains both files until strict coverage
    // requires every track to match.
    await expect(page.locator('.folder-file-row')).toHaveCount(2);
    await panel.getByRole('checkbox', { name: 'Every track must meet quality conditions' }).check();
    await page.clock.fastForward(350);
    await expect(page.locator('.folder-item-card')).toHaveCount(0);
    await panel.getByRole('checkbox', { name: 'Every track must meet quality conditions' }).uncheck();
    await page.clock.fastForward(350);
    await expect(page.locator('.folder-file-row')).toHaveCount(2);
    await panel.getByRole('button', { name: 'Ranking', exact: true }).click();
    await panel.getByRole('button', { name: 'Custom…', exact: true }).click();
    const preferred = page.waitForResponse(response => response.ok()
      && response.request().method() === 'POST'
      && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
      && response.request().postDataJSON()?.refinementSettings?.preferredCond?.formats?.replace?.join(',') === 'flac');
    await panel.getByRole('textbox', { name: 'Comma-separated preferred formats', exact: true }).fill('flac');
    await page.clock.fastForward(350);
    await preferred;
    const refined = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
      && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
      && response.request().postDataJSON()?.refinementSettings?.preferredCond?.minBitrate === 256);
    await panel.getByLabel('Min bitrate kbps').fill('256');
    await page.clock.fastForward(350);
    const view = await (await refined).json() as Schema<'SearchViewSummaryDto'>;
    await page.keyboard.press('Escape');
    // One FLAC does not carry a mixed-format folder into the preferred tier.
    await expect(page.locator('.result-tier:not(.preferred-tier) .folder-item-card')).toHaveCount(1);
    await page.locator('.folder-file-row input[type=checkbox]').first().check();
    await page.getByRole('button', { name: 'Select all', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();

    const lateSelection = page.waitForResponse(async response => response.ok()
      && response.request().method() === 'POST'
      && /\/api\/search-views\/[^/]+\/selection-counts$/.test(new URL(response.url()).pathname)
      && Number((await response.json()).lockedFileCount) === 2);
    await daemon.command('next-search-batch');
    await expect(page.locator('.folder-item-card')).toHaveCount(2);
    await expect(page.locator('.folder-file-row')).toHaveCount(6);
    await expect(page.locator('.folder-file-row.locked')).toHaveCount(2);
    await expect(page.locator('.folder-item-card').filter({ hasText: '03 - Locked' })).toHaveCount(1);
    await expect(page.locator('.result-tier:not(.preferred-tier) .folder-item-card')).toHaveCount(2);
    await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
    await page.getByRole('button', { name: 'Deselect all', exact: true }).click();
    await page.locator('.folder-file-row:not(.locked) input[type=checkbox]').first().check();
    await page.getByRole('button', { name: 'Select all', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Download 4', exact: true })).toBeEnabled();
    const selected = await (await lateSelection).json() as Schema<'CountSearchViewSelectionResponseDto'>;
    expect(selected).toMatchObject({ publicFileCount: 4, lockedFileCount: 2 });
    const liveResponse = await page.request.get(`/api/search-views/${view.viewId}`);
    expect(liveResponse.ok(), await liveResponse.text()).toBe(true);
    const live = await liveResponse.json() as Schema<'SearchViewSummaryDto'>;
    expect(live.isComplete).toBe(false);
    expect(live.counters).toMatchObject({ publicFileCount: 4, lockedFileCount: 2,
      projectedFileCount: 6, projectedPublicFileCount: 4, projectedLockedFileCount: 2,
      preferredFileCount: 1, otherFileCount: 5, topLevelItemCount: 2 });
    await page.setViewportSize({ width: 390, height: 900 });
    const toolbar = page.getByLabel('Selection actions');
    await expect(toolbar).not.toContainText('locked');
    const bounds = await toolbar.locator('button, .floating-selection-detail').evaluateAll(elements => elements.map(element => {
      const box = element.getBoundingClientRect();
      return { left: box.left, right: box.right, top: box.top, bottom: box.bottom };
    }));
    for (const [index, box] of bounds.entries()) {
      expect(box.left).toBeGreaterThanOrEqual(70);
      expect(box.right).toBeLessThanOrEqual(376);
      for (const other of bounds.slice(index + 1))
        expect(box.right <= other.left || other.right <= box.left || box.bottom <= other.top || other.bottom <= box.top).toBe(true);
    }
    await daemon.command('finish-search');
    await expect(page.locator('.search-results-summary')).toBeVisible();
    await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
    const completedResponse = await page.request.get(`/api/search-views/${view.viewId}`);
    expect(completedResponse.ok(), await completedResponse.text()).toBe(true);
    const completed = await completedResponse.json() as Schema<'SearchViewSummaryDto'>;
    expect(completed.isComplete).toBe(true);
    expect(completed.counters).toEqual(live.counters);
    expect(searches).toBe(1);

    await page.getByRole('button', { name: 'Download options', exact: true }).click();
    await page.getByRole('region', { name: 'Download options' })
      .getByRole('checkbox', { name: 'Load full album folder before downloading' }).uncheck();
    const committed = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
      && /\/api\/search-views\/[^/]+\/commit$/.test(new URL(response.url()).pathname));
    await page.getByRole('button', { name: 'Download 4', exact: true }).click();
    const accepted = await committed;
    expect(accepted.request().postDataJSON().selection).toEqual({ mode: 'AllExcept', refs: [] });
    const receipt = await accepted.json() as Schema<'CommitSearchViewSelectionResponseDto'>;
    expect(Number(receipt.submittedCount)).toBe(2);
    // Album roots are public folders; their locked children are excluded from
    // the materialized plan rather than rejected as separate requested roots.
    expect(Number(receipt.rejectedCount)).toBe(0);
    expect(receipt.rejectionReasons).toEqual([]);
    await page.goto('/downloads');
    await expect(page.locator('.folder-file-row')).toHaveCount(4);
    await expect(page.locator('.folder-file-state.complete')).toHaveCount(4);
    const transfersResponse = await page.request.get('/api/transfers?direction=Download');
    expect(transfersResponse.ok(), await transfersResponse.text()).toBe(true);
    const files = (await transfersResponse.json() as Schema<'TransferTimelinePageDto'>).items;
    expect(files.map(file => `${file.identity.username}:${file.status.terminalOutcome}:${file.identity.filename}`).sort()).toEqual([
      'fixture-peer:Succeeded:Music\\Artist\\Album\\01 - Track.flac',
      'fixture-peer:Succeeded:Music\\Artist\\Album\\01 - Track.mp3',
      'second-peer:Succeeded:Music\\Artist\\Album\\02 - Track.flac',
      'second-peer:Succeeded:Music\\Artist\\Album\\02 - Track.mp3',
    ]);
    for (const file of files) expect((await stat(file.status.localPath!)).size).toBe(128);
  });
});

test('keeps a grouped track choice and all-except plan through live group reordering', async ({ page, daemon }, testInfo) => {
  await daemon.command('downloaded-groups');
  await daemon.command('staged-rich-group-search');
  await page.goto('/jobs');
  await chooseSearchMode(page, 'Song Groups');
  await page.locator('#global-search-simple').fill('Fixture');
  await page.getByRole('button', { name: 'split', exact: true }).click();
  await page.locator('#global-search-artist').press('Enter');

  const groups = page.locator('.group-results-list > .group-result-group');
  await expect(groups).toHaveCount(3);
  await expect(page.locator('.search-results-summary')).toContainText('3 groups');
  await expect(groups.nth(0)).toContainText('Fixture Alpha');
  await expect(groups.nth(1)).toContainText('Fixture Beta');
  await expect(groups.nth(2)).toContainText('Fixture Gamma');
  await expect(groups.locator('.audio-detail')).toHaveText(['320 kbps', '320 kbps', '320 kbps']);
  await expect(groups.locator('.item-length-detail')).toHaveText(['3:30', '3:30', '3:30']);
  await expect(groups.first().locator('.group-options-button')).toContainText('2 options');
  const alpha = groups.filter({ hasText: 'Fixture Alpha' });
  const beta = groups.filter({ hasText: 'Fixture Beta' });
  await expect(alpha.getByText('Downloaded before', { exact: true })).toBeVisible();
  await expect(beta.getByText('Downloaded before', { exact: true })).toHaveCount(0);
  const alternatives = page.waitForResponse(response => response.ok()
    && new URL(response.url()).pathname.endsWith('/options'));
  await alpha.locator('.group-options-button').click();
  const optionsPage = await (await alternatives).json() as Schema<'SearchViewTrackGroupOptionPageDto'>;
  const chosen = optionsPage.items.find(item => item.username === 'second-peer')!;
  expect(chosen).toBeTruthy();
  const dialog = page.getByRole('dialog');
  const filter = dialog.getByRole('textbox', { name: 'Filter group options' });
  await expect(dialog.locator('.group-option')).toHaveCount(2);
  await expect(alpha.locator('.peer-queue-stat')).toHaveText('0 queued');
  await expect(dialog.locator('.peer-queue-stat')).toHaveText(['0 queued', '0 queued']);
  const dialogBounds = await dialog.boundingBox();
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  await page.route('**/options?*', async route => {
    await pending;
    await route.continue();
  }, { times: 1 });
  await filter.fill('[missing]');
  try {
    await expect(dialog.getByRole('status', { name: 'Loading options' })).toBeVisible();
    expect(await dialog.boundingBox()).toEqual(dialogBounds);
  } finally { release(); }
  await expect(dialog.locator('.search-results-empty')).toBeVisible();
  expect(await dialog.boundingBox()).toEqual(dialogBounds);
  await filter.fill('');
  await expect(dialog.locator('.group-option')).toHaveCount(2);
  await filter.fill('SECOND-');
  await expect(dialog.locator('.group-option')).toHaveCount(1);
  expect(await dialog.boundingBox()).toEqual(dialogBounds);
  await expect(dialog.locator('.username-link mark')).toHaveText('second-');
  await page.getByRole('dialog').locator('.group-option').filter({ hasText: 'second-peer' })
    .getByRole('button', { name: 'Use this option', exact: true }).click();
  await page.getByRole('button', { name: 'Select all', exact: true }).click();
  await beta.getByRole('button', { name: 'Deselect Fixture Beta', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  const outputDirectory = testInfo.outputPath('live-track-groups');
  await page.getByRole('button', { name: 'Download options', exact: true }).click();
  const options = page.getByRole('region', { name: 'Download options' });
  await options.getByRole('textbox', { name: 'Output directory' }).fill(outputDirectory);
  await options.getByRole('button', { name: 'Close download options', exact: true }).click();

  await daemon.command('next-search-batch');
  await expect(groups.locator('.group-result-identity strong')).toHaveText([
    'Fixture Alpha', 'Fixture Gamma', 'Fixture Beta', 'Fixture Delta',
  ]);
  await expect(page.locator('.search-results-summary')).toContainText('10 files');
  await expect(alpha.locator('.group-options-button')).toContainText('3 options');
  await expect(alpha.locator('.group-result-source')).toContainText('second-peer');
  await expect(groups.filter({ hasText: 'Fixture Gamma' }).locator('.group-result-source')).toContainText('late-peer');
  await expect(beta.getByRole('button', { name: 'Select Fixture Beta', exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await daemon.command('finish-search');
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  const committed = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && /\/api\/search-views\/[^/]+\/commit$/.test(new URL(response.url()).pathname));
  await page.getByRole('button', { name: 'Download 2', exact: true }).click();
  const response = await committed;
  const request = response.request().postDataJSON() as Schema<'CommitSearchViewSelectionRequestDto'>;
  expect(request.selection.mode).toBe('AllExcept');
  expect(request.selection.refs).toHaveLength(1);
  expect(request.useRepresentativeWhenUnchosen).toBe(true);
  expect(request.chosenOptions).toEqual({ [optionsPage.groupRef]: chosen.ref });
  expect(request.options?.outputParentDir).toBe(outputDirectory);
  const receipt = await response.json() as Schema<'CommitSearchViewSelectionResponseDto'>;
  expect(Number(receipt.submittedCount)).toBe(2);
  expect(Number(receipt.rejectedCount)).toBe(0);
  await page.goto('/downloads');
  let transfers: Schema<'TransferStateDto'>[] = [];
  await expect.poll(async () => {
    const result = await page.request.get('/api/transfers?direction=Download&limit=100');
    expect(result.ok(), await result.text()).toBe(true);
    transfers = (await result.json() as Schema<'TransferTimelinePageDto'>).items;
    return transfers.map(item => `${item.identity.username}:${item.status.terminalOutcome}:${item.identity.filename}`).sort();
  }).toEqual([
    'fixture-peer:Succeeded:Fixture\\Fixture Gamma.mp3',
    'second-peer:Succeeded:Fixture\\Fixture Alpha.mp3',
  ]);
  for (const transfer of transfers) {
    expect(transfer.status.localPath).toBe(join(outputDirectory, win32.basename(transfer.identity.filename!)));
    expect((await stat(transfer.status.localPath!)).size).toBe(8_000_000);
  }
  const jobsResponse = await page.request.get(
    `/api/jobs?submissionId=${receipt.submissionId}&includeAll=true&limit=100`);
  expect(jobsResponse.ok(), await jobsResponse.text()).toBe(true);
  const songs = (await jobsResponse.json() as Schema<'PageDtoOfJobSummaryDto'>).items.filter(job => job.display.kind === 'Song');
  expect(songs).toHaveLength(2);
  for (const song of songs) {
    const detailResponse = await page.request.get(`/api/jobs/${song.jobId}`);
    expect(detailResponse.ok(), await detailResponse.text()).toBe(true);
    const detail = await detailResponse.json() as Schema<'JobDetailDto'>;
    expect(detail.payload?.kind).toBe('Song');
    if (detail.payload?.kind !== 'Song') throw new Error('Expected a selected song download.');
    expect(Number(detail.payload.candidateCount)).toBe(1);
  }
});

test('downloads only checked public files from a mixed chosen group album folder', async ({ page, daemon }) => {
  await page.clock.install();
  const searchSubmissions: string[] = [];
  page.on('request', request => {
    if (request.method() === 'POST' && new URL(request.url()).pathname === '/api/jobs')
      searchSubmissions.push(request.url());
  });
  await daemon.command('downloaded-groups');
  await daemon.command('mixed-album-group-search');
  await page.goto('/jobs');
  await chooseSearchMode(page, 'Album Groups');
  await page.locator('#global-search-simple').fill('Fixture Album');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.search-results-summary')).toContainText('4 files');
  await expect(page.locator('.search-results-summary')).toContainText('2 locked');
  await expect(page.locator('.group-result-group').getByText('Downloaded before', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  const config = page.getByRole('region', { name: "This search's settings" });
  await config.getByLabel('Hide locked files', { exact: true }).check();
  await expect(page.locator('.folder-file-row.locked')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Remove locked files filter' })).toBeVisible();
  await config.getByRole('button', { name: 'Ranking', exact: true }).click();
  await expect(config.getByLabel('Prefer unlocked files', { exact: true })).toBeChecked();
  await page.getByRole('button', { name: 'Remove locked files filter' }).click();
  await expect(page.locator('.folder-file-row.locked')).toHaveCount(1);
  await page.keyboard.press('Escape');
  await page.locator('.group-options-button').click();
  const dialog = page.getByRole('dialog', { name: /Fixture Album.*options/i });
  await dialog.getByRole('textbox', { name: 'Filter group options' }).fill('INTRO.');
  await expect(dialog.locator('.folder-file-row mark')).toHaveText(['Intro.', 'Intro.']);
  const secondPeer = dialog.locator('.group-option').filter({ hasText: 'second-peer' });
  await expect(secondPeer.locator('.peer-queue-stat')).toHaveText('7 queued');
  await secondPeer.locator('.group-option-card-picker').click();
  await expect(dialog).toHaveCount(0);
  const album = page.locator('.group-result-group');
  await expect(album.locator('.peer-queue-stat')).toHaveText('7 queued');
  await expect(album.locator('.folder-file-row')).toHaveCount(3);
  await album.focus();
  await page.keyboard.press('Space');
  await expect(album).not.toHaveClass(/selected/);
  await page.keyboard.press('Space');
  await expect(album).toHaveClass(/selected/);
  const intro = album.locator('.folder-file-row').filter({ hasText: 'Intro.flac' }).getByRole('checkbox');
  const finale = album.locator('.folder-file-row').filter({ hasText: 'Finale.flac' }).locator('input[type="checkbox"]');
  const lockedRow = album.locator('.folder-file-row').filter({ hasText: 'Locked.flac' });
  await expect(lockedRow).toHaveClass(/locked/);
  await expect(lockedRow.getByRole('img', { name: 'Locked', exact: true })).toBeVisible();
  await expect(lockedRow.getByRole('checkbox')).toHaveCount(0);
  await album.locator('.folder-file-row').filter({ hasText: 'Intro.flac' }).click();
  await expect(intro).not.toBeChecked();
  await expect(finale).toBeChecked();
  // From a row just cleared to a selected one, the range clears; from a selected row it selects.
  await finale.click({ modifiers: ['Shift'] });
  await expect(finale).not.toBeChecked();
  await expect(intro).not.toBeChecked();
  await finale.click();
  await intro.click({ modifiers: ['Shift'] });
  await expect(intro).toBeChecked();
  await expect(finale).toBeChecked();
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await expect(page.locator('.floating-selection-detail')).toHaveCount(0);
  const allExceptCount = page.waitForResponse(response => response.ok()
    && new URL(response.url()).pathname.endsWith('/selection-counts')
    && Object.values((response.request().postDataJSON() as Schema<'CountSearchViewSelectionRequestDto'>).albumFileSelections ?? {})
      .some(selection => selection.mode === 'AllExcept' && selection.refs.length === 1));
  const toolbar = page.getByLabel('Selection actions');
  const download = toolbar.locator('.floating-download-action');
  const settledLabel = await download.innerText();
  const settledBounds = await toolbar.boundingBox();
  let releaseCount!: () => void;
  const recount = new Promise<void>(resolve => { releaseCount = resolve; });
  await page.route('**/selection-counts', async route => {
    await recount;
    await route.continue();
  }, { times: 1 });
  await page.clock.pauseAt(await page.evaluate(() => Date.now() + 1_000));
  try {
    await finale.uncheck();
    await expect(download).toBeDisabled();
    expect(await download.innerText()).toBe(settledLabel);
    expect(await toolbar.boundingBox()).toEqual(settledBounds);
    await expect(download).toHaveCSS('opacity', '1');
    await page.clock.fastForward(1_000);
    expect(await download.innerText()).not.toBe(settledLabel);
    await expect(download).toBeDisabled();
  } finally {
    releaseCount();
    await page.clock.resume();
  }
  await expect(album).toHaveClass(/partial/);
  const excludedCount = await (await allExceptCount).json() as Schema<'CountSearchViewSelectionResponseDto'>;
  expect(Number(excludedCount.publicFileCount)).toBe(1);
  expect(Number(excludedCount.lockedFileCount)).toBe(1);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();

  // Explicit child selection includes only the checked public file.
  await page.locator('.floating-deselect-action').click();
  await expect(intro).not.toBeChecked();
  const onlyCount = page.waitForResponse(response => response.ok()
    && new URL(response.url()).pathname.endsWith('/selection-counts')
    && Object.values((response.request().postDataJSON() as Schema<'CountSearchViewSelectionRequestDto'>).albumFileSelections ?? {})
      .some(selection => selection.mode === 'Only' && selection.refs.length === 1));
  await intro.check();
  const includedCount = await (await onlyCount).json() as Schema<'CountSearchViewSelectionResponseDto'>;
  expect(Number(includedCount.publicFileCount)).toBe(1);
  expect(Number(includedCount.lockedFileCount)).toBe(0);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  await page.getByRole('button', { name: 'Download options', exact: true }).click();
  const downloadOptions = page.getByRole('region', { name: 'Download options' });
  await expect(downloadOptions.getByRole('checkbox', { name: 'Skip existing downloads' })).toBeVisible();
  await expect(downloadOptions
    .getByRole('checkbox', { name: 'Load full album folder before downloading' })).toHaveCount(0);
  await downloadOptions.getByRole('button', { name: 'Close download options', exact: true }).click();
  const committed = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST'
    && new URL(response.url()).pathname.endsWith('/commit'));
  await page.getByRole('button', { name: 'Download 1', exact: true }).click();
  const commit = await committed;
  const expression = commit.request().postDataJSON() as Schema<'CommitSearchViewSelectionRequestDto'>;
  expect(expression.selection.mode).toBe('Only');
  expect(expression.selection.refs).toHaveLength(1);
  expect(Object.values(expression.chosenOptions ?? {})).toHaveLength(1);
  expect(Object.values(expression.albumFileSelections ?? {})).toMatchObject([{ mode: 'Only' }]);
  expect(Object.values(expression.albumFileSelections ?? {})[0]!.refs).toHaveLength(1);
  const receipt = await commit.json() as Schema<'CommitSearchViewSelectionResponseDto'>;
  expect(Number(receipt.submittedCount)).toBe(1);
  expect(Number(receipt.rejectedCount)).toBe(0);
  await expect(page.locator('.app-notification')).toContainText('1 download requested');
  await page.goto('/downloads');
  await expect(page.locator('.folder-item-card')).toHaveCount(1);
  await expect(page.locator('.folder-file-row')).toHaveCount(1);
  await expect(page.locator('.folder-file-state.complete')).toHaveCount(1);
  await expect(page.locator('.folder-item-card')).toContainText('Intro.flac');
  await expect(page.locator('.folder-item-card')).not.toContainText('Finale.flac');
  await expect(page.locator('.folder-item-card')).not.toContainText('Bonus.flac');
  await expect(page.locator('.folder-item-card')).not.toContainText('Locked.flac');
  const transfers = await page.request.get('/api/transfers?direction=Download&limit=100');
  expect(transfers.ok(), await transfers.text()).toBe(true);
  const timeline = await transfers.json() as Schema<'TransferTimelinePageDto'>;
  expect(timeline.items).toHaveLength(1);
  expect(timeline.items[0]).toMatchObject({
    identity: { username: 'second-peer', filename: 'Second\\Fixture Album\\01 - Intro.flac' },
    status: { terminalOutcome: 'Succeeded' },
    progress: { totalBytes: 128, bytesTransferred: 128 },
  });
  expect(basename(dirname(timeline.items[0]!.status.localPath!))).toBe('Fixture Album');
  expect((await stat(timeline.items[0]!.status.localPath!)).size).toBe(128);
  expect(searchSubmissions).toHaveLength(1);
});

test('pages album alternative files without hiding the card picker', async ({ page, daemon }) => {
  await daemon.command('paged-album-group-search');
  await page.goto('/jobs');
  await chooseSearchMode(page, 'Album Groups');
  await page.locator('#global-search-simple').fill('Fixture Album');
  await page.locator('#global-search-simple').press('Enter');
  await page.locator('.group-options-button').click();
  const dialog = page.getByRole('dialog', { name: /Fixture Album.*options/i });
  await expect(dialog.locator('.group-option')).toHaveCount(50);
  const filter = dialog.getByRole('textbox', { name: 'Filter group options' });
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(filter).toBeInViewport();
  await expect(dialog.getByRole('button', { name: 'Close options' })).toBeInViewport();
  await filter.fill('second-peer');
  await expect(dialog.locator('.username-link mark')).toHaveText('second-peer');
  await filter.fill('extra-peer');
  await expect(dialog.locator('.group-option')).toHaveCount(50);
  await dialog.getByRole('button', { name: 'Load more', exact: true }).click();
  await expect(dialog.locator('.group-option')).toHaveCount(99);
  await expect(dialog.getByRole('button', { name: 'Load more', exact: true })).toHaveCount(0);
  await filter.fill('second\\fixture');
  const alternative = dialog.locator('.group-option').filter({ hasText: 'second-peer' });
  await expect(alternative.locator('.folder-file-row')).toHaveCount(25);
  await expect(alternative.locator('.folder-heading-path mark')).toHaveText(['Second\\', 'Fixture']);
  await alternative.locator('.group-option-card-picker').click();
  await expect(page.locator('.group-options-button')).toContainText('101 / 101');
  await expect(dialog).toHaveCount(0);
  await expect(page.locator('.group-result-group')).toContainText('25 - Track.flac');
  const neighbor = page.waitForResponse(response => new URL(response.url()).pathname.endsWith('/options'));
  await page.getByRole('button', { name: 'Previous option' }).click();
  const neighborPage = await (await neighbor).json() as Schema<'SearchViewAlbumGroupOptionPageDto'>;
  expect(neighborPage.items).toHaveLength(1);
  expect(neighborPage.positions).toEqual([100]);
  await expect(page.locator('.group-options-button')).toContainText('100 / 101');
});

test('opens several picked albums as one described batch whose jobs are told apart', async ({ page, daemon }) => {
  await daemon.command('album-group-search');
  await page.goto('/jobs');
  await page.locator('#global-search-simple').fill('Fixture Album');
  await page.locator('#global-search-simple').press('Enter');
  const cards = page.locator('.folder-item-card');
  await expect(cards).toHaveCount(2);
  for (const index of [0, 1]) {
    await cards.nth(index).focus();
    await page.keyboard.press('Space');
  }
  const download = page.getByRole('button', { name: /^Download \d+$/ });
  await expect(download).toBeEnabled();
  const committed = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname.endsWith('/commit'));
  await download.click();
  const receipt = await (await committed).json() as Schema<'CommitSearchViewSelectionResponseDto'>;
  expect(Number(receipt.submittedCount)).toBe(2);

  // The batch opens directly instead of a Jobs list filtered to one row.
  await page.getByTestId('open-download-job').click();
  await expect(page).toHaveURL(new RegExp(`/jobs/${receipt.jobId}`));
  await expect(page).not.toHaveURL(/submission=/);

  // The detail page describes the batch the same way its row does.
  await expect(page.locator('.job-detail-title h1')).toHaveText('Fixture Album');
  await expect(page.locator('.job-detail-meta')).toContainText('Search selection · 2 albums');

  // The search it came from is where it started, not one of its jobs.
  const source = page.locator('.job-source-section');
  await expect(source.getByRole('heading')).toHaveText('Started from');
  await expect(source.getByTestId('job-row')).toHaveCount(1);
  const jobs = page.locator('.job-related-section:not(.job-source-section)');
  await expect(jobs.getByRole('heading')).toHaveText('Jobs');
  const rows = jobs.getByTestId('job-row');
  await expect(rows).toHaveCount(2);

  // Each pick is titled by its folder and names its peer after the type.
  const shown = await rows.evaluateAll(items => items.map(item => ({
    title: item.querySelector('.search-history-query')!.textContent!.trim(),
    type: item.querySelector('.job-kind-mark')!.getAttribute('aria-label')! })));
  for (const row of shown) expect(row.type).toMatch(/^Album · \S/);
  expect(new Set(shown.map(row => `${row.title} | ${row.type}`)).size).toBe(2);

  // Downloads returns to the batch, and leads on to its list even when the batch is gone by then.
  const downloads = page.locator('[data-page="downloads"]');
  await page.goBack();
  await expect(page.locator('[data-page="searches"]')).toHaveAttribute('aria-current', 'page');
  await page.route(`**/api/jobs/${receipt.jobId}`, route => route.fulfill({ status: 404, body: '{}' }));
  await downloads.click();
  await expect(page.getByTestId('job-unavailable')).toBeVisible();
  await expect(downloads).toHaveAttribute('aria-current', 'page');

  // In the Jobs list the batch is described by where it came from and what it holds.
  await downloads.click();
  const batch = page.getByTestId('job-row').filter({ hasText: 'Search selection · 2 albums' });
  await expect(batch).toHaveCount(1);
  await expect(batch.locator('.search-history-query')).toHaveText('Fixture Album');
  await expect(page.getByText('Showing one download request')).toHaveCount(0);
});

test('opens the full folder of a found track as an album, loading in every view until it is read', async ({ page, daemon }) => {
  await daemon.command('album-group-search');
  await daemon.command('hold-directory-browse');
  await page.goto('/jobs');
  await chooseSearchMode(page, 'Track Search');
  await page.locator('#global-search-simple').fill('Intro');
  await page.locator('#global-search-simple').press('Enter');
  await page.locator('.file-item-card').filter({ hasText: 'Second' }).filter({ hasText: 'Intro' }).locator('[data-action="open-folder"]').click();
  await expect(page).toHaveURL(/results=album$/);
  const folder = page.locator('.folder-item-card').filter({ hasText: 'Second' });
  await expect(page.locator('.folder-item-card').first()).toContainText('Second');
  await expect(folder.locator('.folder-contents-state.retrieving')).toBeVisible();
  // A filter applies to the view that shows, and goes along to the others and back.
  const cards = page.locator('.folder-item-card, .file-item-card');
  const filter = page.getByRole('textbox', { name: 'Filter search results', exact: true });
  const filtered = async () => {
    await expect(filter).toHaveValue('second');
    await expect(cards.filter({ hasNotText: 'Second' })).toHaveCount(0);
    await expect(cards.filter({ hasText: 'Second' })).not.toHaveCount(0);
  };
  await expect(cards.filter({ hasNotText: 'Second' })).not.toHaveCount(0);
  await filter.fill('second');
  await filtered();
  for (const mode of ['track', 'album']) {
    await page.getByTestId('view-as').click();
    await page.locator(`[data-action="view-as-${mode}"]`).click();
    await expect(folder.locator('.folder-contents-state.retrieving')).toHaveCount(mode === 'album' ? 1 : 0);
    await filtered();
  }
  await expect(page.locator('.folder-contents-state')).toHaveCount(1);
  // The track's menu leads there as well.
  await page.goBack();
  await expect(page.locator('.file-item-card')).not.toHaveCount(0);
  await filtered();
  await page.locator('.file-item-card').filter({ hasText: 'Second' }).filter({ hasText: 'Intro' }).click({ button: 'right' });
  await page.getByTestId('open-folder').click();
  await expect(folder.locator('.folder-contents-state.retrieving')).toBeVisible();
  await daemon.command('release-directory-browse');
  await expect(folder.locator('.folder-contents-state.complete')).toBeVisible();
  await expect(folder.locator('.folder-file-row')).toHaveCount(3);
});

test('preserves an independent global draft when opening a retained search', async ({ page, daemon }) => {
  await daemon.command('album-group-search');
  await page.goto('/jobs');
  await page.locator('#global-search-simple').fill('Fixture Album');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-item-card')).toHaveCount(2);
  // A direct link opens the result without populating the new-search composer.
  await page.reload();
  await expect(page.locator('.folder-item-card')).toHaveCount(2);
  await expect(page.locator('#global-search-simple')).toHaveValue('');
  await page.getByTestId('detail-back').click();
  await page.getByRole('button', { name: 'split', exact: true }).click();
  await page.locator('#global-search-artist').fill('Fixture');
  await expect(page.locator('#global-search-title')).toHaveValue('');
  await chooseSearchMode(page, 'Album Groups');
  await page.locator('.search-history-open').filter({ hasText: 'Fixture Album' }).click();
  await expect(page.locator('.folder-item-card')).toHaveCount(2);
  await expect(page.locator('#global-search-artist')).toHaveValue('Fixture');
  await expect(page.locator('#global-search-title')).toHaveValue('');
  await expect(page.getByRole('button', { name: /Search result mode: Album Groups/ })).toBeVisible();
  const accepted = page.waitForResponse(response => response.ok()
    && response.request().method() === 'POST' && new URL(response.url()).pathname === '/api/jobs');
  await page.locator('#global-search-artist').press('Enter');
  const response = await accepted;
  expect(response.request().postDataJSON().job.albumQuery).toMatchObject({ artist: 'Fixture', album: null, searchHint: null });
  const job = await response.json() as Schema<'JobSummaryDto'>;
  const title = job.display.itemName ?? job.display.queryText!;
  expect(title).toBe('Fixture');
  await expect(page.locator('.search-results-title h1')).toHaveText(title);
  await expect(page.locator('.group-results-list > .group-result-group')).not.toHaveCount(0);
  await expect(page.locator('.search-results-summary')).toContainText(/\d+ groups?/);
  await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: 'Searches' }).click();
  await expect(page.locator('.search-history-row').filter({ hasText: title }).getByText(title, { exact: true })).toBeVisible();
});

test('distinguishes waiting for peers from a completed search with no returned files', async ({ page, daemon }) => {
  // Delay real live updates during the browser-boundary projection check below.
  let holdUpdates = false;
  let releaseUpdates!: () => void;
  const released = new Promise<void>(resolve => { releaseUpdates = resolve; });
  await page.routeWebSocket('**/api/events?**', route => {
    const server = route.connectToServer();
    server.onMessage(async message => {
      if (holdUpdates) await released;
      route.send(message);
    });
  });
  await daemon.command('empty-search');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Empty fixture');
  await page.locator('#global-search-simple').press('Enter');
  const loading = page.locator('.loading-indicator.blocking');
  await expect(loading).toHaveAttribute('aria-label', 'Searching');
  await expect(loading).toHaveText('');
  await expect(loading).toHaveCSS('border-style', 'none');
  await expect(loading.locator('.resource-state-dot')).toBeVisible();
  await expect(page.locator('.search-results-empty')).toHaveCount(0);
  await daemon.command('finish-search');
  await expect(loading).toHaveCount(0);
  await expect(page.locator('.search-results-empty')).toHaveText('No resultsNo files were returned by peers.');
  const refined = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname));
  await page.getByRole('textbox', { name: 'Filter search results' }).fill('No such file');
  await refined;
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  await expect(page.locator('.search-results-empty')).toHaveText('No resultsNo files were returned by peers.');

  // A finished job can have a fresh projection that has not caught up yet.
  // Simulate pending projection/count fields, keeping real job state and empty pages.
  await page.route('**/api/jobs/*/search-views', async route => {
    const response = await route.fetch();
    const summary = await response.json() as Schema<'SearchViewSummaryDto'>;
    await route.fulfill({ response, json: { ...summary, isComplete: false,
      counters: { ...summary.counters, publicFileCount: 12 } } });
  });
  await page.route('**/api/search-views/*/updates?**', async route => {
    await released;
    await route.continue();
  });
  holdUpdates = true;
  try {
    await page.reload();
    await expect(loading).toHaveAttribute('aria-label', 'Loading search results');
    // A retained search waits for its complete projection before showing any
    // result summary or empty state; catch-up must not flash partial results.
    await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
    await expect(page.locator('.search-results-empty')).toHaveCount(0);
    await expect(loading).toHaveText('');
    await expect(page.getByText('Searching', { exact: true })).toHaveCount(0);
  } finally {
    holdUpdates = false;
    releaseUpdates();
  }
  await expect(loading).toHaveCount(0);
  await expect(page.locator('.search-results-empty')).toHaveText('No resultsNo files were returned by peers.');
});

test('asks which suggestion index to download before downloading one', async ({ page, daemon }) => {
  await daemon.command('search-completions-unchosen');
  await page.route('**/api/search-completions/index', route => route.fulfill({ json: {
    standard: { downloadBytes: 450_000_000, diskBytes: 900_000_000 },
    full: { downloadBytes: 1_600_000_000, diskBytes: 2_700_000_000 },
  } }));
  const stored: unknown[] = [];
  // Tests have no settings file; the choice is what the window stores.
  await page.route('**/api/settings', route => {
    stored.push(route.request().postDataJSON());
    return route.fulfill({ json: { settings: [] } });
  });
  await page.goto('/jobs');
  const prompt = page.getByTestId('search-index');
  await expect(page.locator('#global-search-simple')).toBeVisible();
  await expect(prompt).toHaveCount(0);
  await chooseSearchMode(page, 'Album Search');
  await page.locator('#global-search-simple').focus();
  await expect(prompt.locator('[data-action="search-index-standard"]')).toContainText('450 MB');
  // Opening the mode menu from an unfocused bar shows nothing behind it; closing the menu does.
  await page.locator('#global-search-simple').press('Escape');
  await expect(prompt).toHaveCount(0);
  const picker = page.getByRole('button', { name: /Search result mode:.*Choose mode/ });
  await picker.click();
  await expect(page.getByRole('menuitemradio', { name: 'Album Search', exact: true })).toBeVisible();
  await expect(prompt).toHaveCount(0);
  await picker.click();
  await expect(prompt).toBeVisible();
  await prompt.getByTestId('search-index-covers').check();
  await prompt.locator('[data-action="search-index-standard"]').click();
  expect(stored).toEqual([{ changes: [
    { name: 'web-search-completion-index', text: 'standard' },
    { name: 'web-search-completion-covers', text: 'true' },
  ] }]);
  // File Search has no suggestions to offer.
  await chooseSearchMode(page, 'File Search');
  await page.locator('#global-search-simple').focus();
  await expect(prompt).toHaveCount(0);
});

test('fills in a chosen album suggestion with its track counts', async ({ page, daemon }) => {
  await daemon.command('search-completions');
  // The daemon's answer is stubbed in the browser: tests have no index.
  const asked: string[] = [];
  let answer = () => {};
  const held = new Promise<void>(resolve => answer = resolve);
  await page.route('**/api/search-completions?**', async route => {
    const q = new URL(route.request().url()).searchParams.get('q')!;
    if (q === 'zzyzx') return route.fulfill({ json: { items: [], nextOffset: null } });
    if (new URL(route.request().url()).searchParams.get('kind') === 'Track')
      return route.fulfill({ json: { items: [
        { title: 'Get Lucky', artist: 'Daft Punk feat. Pharrell Williams', coverUrl: null, length: 369,
          album: 'Random Access Memories', albumArtist: 'Daft Punk', minTrackCount: 13, maxTrackCount: 22 },
      ], nextOffset: null } });
    asked.push(q);
    await held;
    if (new URL(route.request().url()).searchParams.get('offset') === '16')
      return route.fulfill({ json: { items: [
        { title: 'Kid A', artist: 'Radiohead', coverUrl: null, minTrackCount: 10, maxTrackCount: 11 },
        { title: 'Amnesiac', artist: 'Radiohead', coverUrl: null, minTrackCount: 11, maxTrackCount: 11 },
      ], nextOffset: null } });
    return route.fulfill({ json: { items: [
      { title: 'OK Computer', artist: 'Radiohead', coverUrl: null, minTrackCount: 12, maxTrackCount: 23 },
      { title: 'Kid A', artist: 'Radiohead', coverUrl: null, minTrackCount: 10, maxTrackCount: 11 },
    ], nextOffset: 16 } });
  });
  await page.goto('/jobs');
  await chooseSearchMode(page, 'Album Search');
  const input = page.locator('#global-search-simple');
  const list = page.getByTestId('search-completions');
  // Text that matches nothing never opens the menu.
  const unmatched = page.waitForResponse(response => response.url().includes('q=zzyzx'));
  await input.fill('zzyzx');
  await unmatched;
  await expect(list).toHaveCount(0);
  // Nor does a pending answer: the menu opens with the suggestions.
  await input.fill('radioh');
  await expect.poll(() => asked).toEqual(['radioh']);
  await expect(list).toHaveCount(0);
  answer();
  await expect(list.getByRole('option')).toHaveCount(3);
  await expect(list).toHaveAttribute('aria-busy', 'false');
  expect(asked).toEqual(['radioh']);
  await input.press('Escape');
  await expect(list).toHaveCount(0);
  await expect(input).toBeFocused();
  await input.fill('radiohe');
  await expect.poll(() => asked).toEqual(['radioh', 'radiohe']);
  // Two suggestions and "Show more", which loads the next page without repeating a release.
  await expect(list.getByRole('option')).toHaveCount(3);
  for (let row = 0; row < 4; row++) await input.press('ArrowDown');
  await expect(list.getByRole('option').nth(2)).toHaveAttribute('aria-selected', 'true');
  await input.press('Enter');
  await expect(list.getByRole('option')).toHaveCount(3);
  await expect(list.locator('[data-action="more-search-completions"]')).toHaveCount(0);
  await expect(list.getByRole('option').nth(2)).toHaveAttribute('aria-selected', 'true');
  await expect(list.getByRole('option').nth(2)).toContainText('Amnesiac');
  await input.press('ArrowUp');
  await expect(list.getByRole('option').nth(1)).toHaveAttribute('aria-selected', 'true');
  // Choosing fills in the search; it does not run it.
  await input.press('Enter');
  await expect(list).toHaveCount(0);
  await expect(page.locator('#global-search-artist')).toHaveValue('Radiohead');
  const title = page.locator('#global-search-title');
  await expect(title).toHaveValue('Kid A');
  await expect(title).toBeFocused();
  // The inserted track count is a custom setting, before the settings were ever opened.
  await expect(page.getByTestId('search-config-toggle').locator('.settings-disclosure-customized')).toBeVisible();
  // The inserted text is not suggested again.
  expect(asked).toEqual(['radioh', 'radiohe', 'radiohe']);
  const submitted = page.waitForRequest(request => request.method() === 'POST' && new URL(request.url()).pathname === '/api/jobs');
  await title.press('Enter');
  const job = (await submitted).postDataJSON();
  expect(job.job.albumQuery).toMatchObject({ artist: 'Radiohead', album: 'Kid A' });
  // The minimum only: an album-search auto-profile turns extract-max-tracks off.
  expect(job.options.downloadSettings.search.necessaryFolderCond).toEqual({ minTrackCount: 10 });
  // Emptying the title removes what the suggestion inserted, even with the artist kept.
  await page.locator('#global-search-title').fill('');
  await expect(page.getByTestId('search-config-toggle').locator('.settings-disclosure-customized')).toHaveCount(0);
  await page.locator('#global-search-artist').fill('');
  // Alt+S merges and splits, starting at the first field. Tab takes only a suggestion's artist;
  // the title is left to type.
  await page.locator('#global-search-title').press('Alt+s');
  await input.fill('radiohead kid');
  await page.locator('#global-search-simple').press('Alt+s');
  await expect(page.locator('#global-search-artist')).toBeFocused();
  await expect(title).toHaveValue('radiohead kid');
  await page.locator('#global-search-artist').press('Alt+s');
  await expect(list).toBeVisible();
  await input.press('ArrowDown');
  await input.press('Tab');
  await expect(page.locator('#global-search-artist')).toHaveValue('Radiohead');
  await expect(title).toHaveValue('');
  await expect(title).toBeFocused();
  // The suggestions go on with that artist, also in another mode.
  await title.press('Shift+ArrowUp');
  await expect(list).toContainText('Get Lucky');
  await title.press('Shift+ArrowDown');
  await expect(list.getByRole('option')).toHaveCount(3);
  // Right opens a suggestion's other ways to insert it, and Left goes back.
  const customized = page.getByTestId('search-config-toggle').locator('.settings-disclosure-customized');
  await title.fill('ok');
  await expect(list.getByRole('option')).toHaveCount(3);
  await title.press('ArrowDown');
  await title.press('ArrowRight');
  await expect(list.locator('[data-action^="search-completion-insert-"]')).toHaveCount(4);
  await title.press('ArrowLeft');
  await expect(list.getByRole('option').first()).toHaveAttribute('aria-selected', 'true');
  // Shift+Tab inserts the title alone, with its track counts.
  await title.press('Shift+Tab');
  await expect(page.locator('#global-search-artist')).toHaveValue('');
  await expect(title).toHaveValue('OK Computer');
  await expect(customized).toBeVisible();
  // Shift+Enter inserts artist and title without the track counts, and without those of the last choice.
  await title.fill('ok');
  await expect(list.getByRole('option')).toHaveCount(3);
  await title.press('ArrowDown');
  await title.press('Shift+Enter');
  await expect(page.locator('#global-search-artist')).toHaveValue('Radiohead');
  await expect(title).toHaveValue('OK Computer');
  await expect(customized).toHaveCount(0);
  // Another mode does not open the suggestions again after a choice or Escape, until more is typed.
  const askedBefore = asked.length;
  for (const key of ['ArrowUp', 'ArrowDown']) await title.press(key);
  await expect(page.getByRole('button', { name: /Search result mode: Album Search/ })).toBeVisible();
  await title.fill('kid');
  await expect(list.getByRole('option')).toHaveCount(3);
  await title.press('Escape');
  await chooseSearchMode(page, 'Track Search');
  await chooseSearchMode(page, 'Album Search');
  await expect(list).toHaveCount(0);
  expect(asked.slice(askedBefore)).toEqual(['kid']);
  // Suggestions that show stay open, also past File Search, which has none.
  await title.fill('kid a');
  await expect(list.getByRole('option')).toHaveCount(3);
  await title.press('Shift+ArrowUp');
  await expect(list).toContainText('Get Lucky');
  await title.press('Shift+ArrowUp');
  await expect(list).toHaveCount(0);
  await page.locator('#global-search-simple').press('Shift+ArrowDown');
  await expect(list).toContainText('Get Lucky');
  // The chevron opens the ways to insert too. A track's album becomes an album search by the album's own artist, with its track counts.
  await page.locator('#global-search-simple').press('Alt+s');
  await title.fill('lucky');
  await list.locator('[data-action="search-completion-options"]').first().click();
  await list.locator('[data-action="search-completion-insert-album"]').click();
  await expect(page.getByRole('button', { name: /Search result mode: Album Search/ })).toBeVisible();
  await expect(page.locator('#global-search-artist')).toHaveValue('Daft Punk');
  await expect(title).toHaveValue('Random Access Memories');
  await expect(customized).toBeVisible();
  // The counts belong to that album search: they neither follow to another mode nor return with it.
  for (const mode of ['Track Search', 'Album Search'] as const) {
    await chooseSearchMode(page, mode);
    await expect(customized).toHaveCount(0);
  }
  await title.fill('');
  await expect(customized).toHaveCount(0);
  // Settings opened before show what a suggestion chosen later adds, and keep it through an edit.
  const settings = page.getByTestId('search-config-toggle');
  const panel = page.locator('.search-config-popover');
  await settings.click();
  await expect(panel.getByLabel('Min bitrate kbps')).toBeVisible();
  await settings.click();
  await title.fill('');
  await title.fill('kid');
  await list.getByRole('option').filter({ hasText: 'Kid A' }).first().click();
  await expect(customized).toHaveCount(1);
  await settings.click();
  await expect(panel.locator('[data-config-field=minTrackCount] input')).toHaveValue('10');
  await panel.getByLabel('Min bitrate kbps').fill('200');
  await expect(panel.getByLabel('Min bitrate kbps')).toHaveValue('200');
  await expect(panel.locator('[data-config-field=minTrackCount] input')).toHaveValue('10');
  await panel.getByTestId('search-config-reset').click();
  await expect(customized).toHaveCount(0);
  await settings.click();
  // Ctrl+Enter on a suggestion inserts it and downloads, as it does for typed text.
  await title.fill('');
  await title.fill('ok');
  await expect(list.getByRole('option')).toHaveCount(3);
  await title.press('ArrowDown');
  await title.press('Control+Enter');
  const dialog = page.getByRole('dialog', { name: 'Automatic download', exact: true });
  await expect(dialog.locator('#new-job-search-artist')).toHaveValue('Radiohead');
  await expect(dialog.locator('#new-job-search-title')).toHaveValue('OK Computer');
  // One chosen in the dialog is a change made there. Reset takes it back, and what the search brought along.
  const field = dialog.locator('#new-job-search-title');
  const changed = dialog.locator('.settings-disclosure-customized');
  const reset = dialog.getByTestId('new-job-settings-reset');
  await expect(changed).toHaveCount(0);
  for (let round = 0; round < 2; round++) {
    await field.fill('');
    await field.fill('kid');
    await dialog.getByTestId('search-completions').getByRole('option').filter({ hasText: 'Kid A' }).first().click();
    await expect(field).toHaveValue('Kid A');
    await expect(changed).toHaveCount(1);
    await reset.click();
    await expect(reset).toHaveCount(0);
  }
});

test('manual-search auto-profiles set per-mode search defaults and leave automatic jobs at their configured defaults', async ({ page, daemon }) => {
  await daemon.command('manual-search-profiles');
  await page.goto('/jobs');
  const modePicker = page.getByRole('button', { name: /Search result mode:.*Choose mode/ });
  const config = page.getByTestId('search-config-toggle');
  const panel = page.locator('.search-config-popover');
  for (const [mode, maxBitrate] of [
    ['Track Search', '768'], ['Album Search', '320'], ['Song Groups', '768'],
    ['Album Groups', '320'], ['File Search', '768'],
  ] as const) {
    await chooseSearchMode(page, mode);
    await config.click();
    await expect(panel.getByLabel('Min bitrate kbps'), mode).toHaveValue('192');
    await expect(panel.getByLabel('Max bitrate kbps'), mode).toHaveValue(maxBitrate);
    await config.click();
  }

  await page.getByTestId('new-job').click();
  const dialog = page.getByRole('dialog', { name: 'Automatic download', exact: true });
  for (const type of ['song', 'album']) {
    if (type === 'album') await dialog.getByTestId('new-job-back').click();
    await dialog.getByTestId(`job-type-${type}`).click();
    await openJobSetting(dialog, 'filtering');
    await expect(dialog.getByLabel('Max bitrate kbps'), type).toHaveValue('768');
    await expect(dialog.getByLabel('Min bitrate kbps'), type).toHaveValue('');
  }
  await dialog.getByPlaceholder('Album title…').fill('Fixture album');
  await dialog.getByTestId('new-job-start').click();
  await daemon.command('wait-search-started');
  expect(daemon.logs()).toContain('E2E_METRIC search-timeout-ms=3200 response-limit=250');
});

test('applies named profiles to a search and refines its results independently', async ({ page, daemon }) => {
  await page.goto('/jobs');
  await chooseSearchMode(page, 'Track Search');
  const query = page.locator('#global-search-simple');
  await query.fill('Fixture');
  await page.getByTestId('search-config-toggle').click();
  const panel = page.locator('.search-config-popover').filter({ visible: true });
  const min = panel.getByLabel('Min bitrate kbps');
  const max = panel.getByLabel('Max bitrate kbps');
  async function toggleProfile() {
    const choice = panel.getByRole('checkbox', { name: 'track-quality', exact: true });
    if (!await choice.isVisible()) await panel.getByTestId('profile-picker').click();
    await choice.click();
  }
  const initialMin = await min.inputValue();
  await toggleProfile();
  await expect(min).toHaveValue('256');
  await max.fill('640');
  await toggleProfile();
  await expect(min).toHaveValue(initialMin);
  await expect(max).toHaveValue('640');
  await toggleProfile();
  await expect(min).toHaveValue('256');
  await min.fill('128');
  const submitted = page.waitForRequest(req => new URL(req.url()).pathname === '/api/jobs');
  await query.press('Enter');
  expect((await submitted).postDataJSON().options).toMatchObject({
    profileNames: ['track-quality'], downloadSettings: { search: { necessaryCond: { minBitrate: 128, maxBitrate: 640 } } },
  });
  await daemon.command('wait-search-started');
  expect(daemon.logs()).toContain('E2E_METRIC search-timeout-ms=2500 response-limit=600');

  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  await expect(min).toHaveValue('128');
  await max.fill('512');
  await toggleProfile();
  await expect(min).toHaveValue('256');
  await expect(max).toHaveValue('512');
  await toggleProfile();
  await expect(min).toHaveValue('128');
  await expect(max).toHaveValue('512');
  await toggleProfile();
  await expect(min).toHaveValue('256');
  await panel.getByTestId('search-config-reset').click();
  await expect(max).toHaveValue('768');
  await toggleProfile();
  await expect(min).toHaveValue('128');
  await expect(max).toHaveValue('640');
});

test('merges empty album and artist fields without losing input or focus', async ({ page }) => {
  await page.goto('/jobs');
  await page.locator('#global-search-simple').fill('Artist - Title');
  await expect(page.locator('#global-search-artist')).toHaveValue('Artist');
  await expect(page.locator('#global-search-title')).toHaveValue('Title');
  await page.getByRole('button', { name: 'merge', exact: true }).click();
  const input = page.locator('#global-search-simple');
  await expect(input).toBeFocused();
  await expect(input).toHaveValue('Artist - Title');
  expect(await input.evaluate((element: HTMLInputElement) => element.selectionStart)).toBe('Artist - Title'.length);
  await input.press('End');
  await input.type(' more');
  await expect(input).toHaveValue('Artist - Title more');
  await expect(page.locator('#global-search-artist')).toHaveCount(0);
  await input.fill('Original title');
  // Model choosing a field before an already-queued animation frame runs.
  // Delayed autofocus must not move subsequent typing into another field.
  const frames = await page.evaluateHandle(() => {
    const request = window.requestAnimationFrame.bind(window);
    const cancel = window.cancelAnimationFrame.bind(window);
    const pending = new Map<number, FrameRequestCallback>();
    let nextId = -1;
    window.requestAnimationFrame = callback => { const id = nextId--; pending.set(id, callback); return id; };
    window.cancelAnimationFrame = id => { if (!pending.delete(id)) cancel(id); };
    return {
      release: () => {
        window.requestAnimationFrame = request;
        window.cancelAnimationFrame = cancel;
        return new Promise<void>(resolve => request(time => {
          for (const callback of pending.values()) callback(time);
          pending.clear();
          resolve();
        }));
      },
    };
  });
  try {
    await page.getByRole('button', { name: 'split', exact: true }).click();
    await page.locator('#global-search-title').selectText();
  } finally { await frames.evaluate(controller => controller.release()); await frames.dispose(); }
  await page.keyboard.insertText('Correct title');
  await expect(page.locator('#global-search-title')).toHaveValue('Correct title');
  await expect(page.locator('#global-search-artist')).toHaveValue('');
  await page.locator('#global-search-artist').press('Backspace');
  await expect(input).toHaveValue('Correct title');
  await expect(input).toBeFocused();
  expect(await input.evaluate((element: HTMLInputElement) => element.selectionStart)).toBe('Correct title'.length);
  await page.getByRole('button', { name: 'split', exact: true }).click();
  await page.locator('#global-search-title').fill('Retained album');
  await page.locator('#global-search-artist').fill('');
  await page.locator('#global-search-artist').press('Backspace');
  await expect(input).toHaveValue('Retained album');
  await expect(input).toBeFocused();
  await chooseSearchMode(page, 'Album Groups');
  await page.getByRole('button', { name: 'split', exact: true }).click();
  await page.locator('#global-search-title').press('Backspace');
  await expect(input).toHaveValue('Retained album');
  await expect(input).toBeFocused();
});

test('cancels the active search and deletes it from the result header', async ({ page, daemon }) => {
  await daemon.command('staged-search');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('song');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-file-row')).toContainText('Fixture song.txt');
  await page.getByRole('button', { name: 'Cancel song', exact: true }).click();
  await expect(page.locator('.search-results-summary')).toContainText('Cancelled');
  await page.getByRole('button', { name: 'Delete song', exact: true }).click();
  await expect(page).toHaveURL(/\/jobs$/);
  await expect(page.locator('.search-history-row').filter({ hasText: 'song' })).toHaveCount(0);
});

test('does not expose the previous search while browser history opens another job', async ({ page }) => {
  const first = await page.request.post('/api/jobs', { data: jobRequest('Search', { queryText: 'Fixture' }) });
  const second = await page.request.post('/api/jobs', { data: jobRequest('Search', { queryText: 'Different' }) });
  expect(first.status()).toBe(202);
  expect(second.status()).toBe(202);
  const firstJob = await first.json() as Schema<'JobSummaryDto'>;
  const secondJob = await second.json() as Schema<'JobSummaryDto'>;
  await page.goto(`/jobs/${firstJob.jobId}`);
  await expect(page.locator('.folder-file-row')).toContainText('Fixture song.txt');

  let markRequested!: () => void;
  const requested = new Promise<void>((resolve) => { markRequested = resolve; });
  let release!: () => void;
  const held = new Promise<void>((resolve) => { release = resolve; });
  await page.route(`**/api/jobs/${secondJob.jobId}`, async (route) => {
    markRequested();
    await held;
    await route.continue();
  });
  await page.evaluate((path) => {
    window.history.pushState(null, '', path);
    window.dispatchEvent(new PopStateEvent('popstate'));
  }, `/jobs/${secondJob.jobId}`);
  await requested;
  await expect(page.getByRole('status', { name: 'Opening job', exact: true })).toBeVisible();
  await expect(page.locator('.folder-file-row')).toHaveCount(0);
  await expect(page.getByRole('button', { name: /^Download \d+$/ })).toHaveCount(0);
  release();
  await expect(page.locator('.search-results-title h1')).toHaveText('Different');
});

test('searches again from one conditioned child, including after a whole-submission rerun, without restarting its sibling', async ({ page, daemon }) => {
  await daemon.command('staged-conditioned-music-search');
  await daemon.command('next-search-batch');
  await daemon.command('finish-search');
  const response = await page.request.post('/api/jobs', { data: jobRequest('JobList', {
    name: 'Search replay batch',
    jobs: [
      { kind: 'TrackSearch', songQuery: { title: 'Track', artistMaybeWrong: false }, includeFullResults: true, groupResults: false, downloadSettings: {
        search: { necessaryCond: { minBitrate: 192 } },
      } },
      { kind: 'Search', queryText: 'Sibling' },
    ],
  }) });
  expect(response.status(), await response.text()).toBe(202);
  const original = await response.json() as Schema<'JobSummaryDto'>;
  let root = original;
  const replayRequests: string[] = [];
  page.on('request', (request) => {
    if (request.method() === 'POST' && new URL(request.url()).pathname.endsWith('/search-views'))
      expect(request.postDataJSON()).not.toHaveProperty('includeFullResults');
    if (request.method() === 'POST' && /\/rerun(?:-search)?$/.test(new URL(request.url()).pathname))
      replayRequests.push(new URL(request.url()).pathname);
  });
  for (const fromRerun of [false, true]) {
    if (fromRerun) {
      const rerun = await page.request.post(`/api/submissions/${original.display.submissionId}/rerun`);
      expect(rerun.status(), await rerun.text()).toBe(202);
      root = await rerun.json() as typeof original;
      expect(root.jobId).not.toBe(original.jobId);
      expect(root.display.submissionId).not.toBe(original.display.submissionId);
    }
    await page.goto(`/jobs/${root.jobId}`);
    await expect(page.locator('[data-testid="job-row"]')).toHaveCount(2);
    await page.locator('[data-testid="job-open"]').filter({ hasText: 'Track' }).click();
    await expect(page).toHaveURL(/\/jobs\/[^/]+\?results=/);
    const originalChildUrl = page.url();
    const originalChildId = new URL(originalChildUrl).pathname.split('/').at(-1)!;
    await expect(page.locator('.search-results-summary')).toBeVisible();
    await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
    await expect(page.locator('.file-item-card')).toHaveText([/01 - Track\./, /01 - Track\./]);
    await page.reload();
    await page.locator('#global-search-simple').fill('Unsubmitted draft');
    const replayResponse = page.waitForResponse(response => response.request().method() === 'POST'
      && new URL(response.url()).pathname === `/api/jobs/${originalChildId}/rerun`);
    await page.getByRole('button', { name: 'Search again', exact: true }).click();
    const accepted = await replayResponse;
    expect(accepted.status(), await accepted.text()).toBe(202);
    await expect(page).not.toHaveURL(originalChildUrl);
    await expect(page.locator('#global-search-simple')).toHaveValue('Unsubmitted draft');
    expect(replayRequests).toContain(`/api/jobs/${originalChildId}/rerun`);
    await expect(page.locator('.search-results-summary')).toBeVisible();
    await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
    await expect(page.locator('.file-item-card')).toHaveText([/01 - Track\./, /01 - Track\./]);

    const replayedJobId = new URL(page.url()).pathname.split('/').at(-1)!;
    const replayedDetail = await page.request.get(`/api/jobs/${replayedJobId}`);
    expect(replayedDetail.ok()).toBeTruthy();
    const replayed = await replayedDetail.json() as Schema<'JobDetailDto'>;
    expect(replayed.summary.display.submissionId).toBeTruthy();
    expect(replayed.summary.display.submissionId).not.toBe(root.display.submissionId);
    const replayedJobs = await page.request.get(
      `/api/jobs?submissionId=${replayed.summary.display.submissionId}&includeAll=true`);
    if (!replayedJobs.ok()) throw new Error(`Replayed jobs query ${replayedJobs.status()}: ${await replayedJobs.text()}`);
    expect((await replayedJobs.json() as Schema<'PageDtoOfJobSummaryDto'>).items).toHaveLength(1);
  }
});

test('retains a downloaded result and recovers after raw-search retention', async ({ page, daemon }) => {
  await daemon.command('hold-download');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture');
  await page.locator('#global-search-simple').press('Enter');
  const file = page.locator('.folder-file-row').filter({ hasText: 'Fixture song.txt' });
  await expect(file).toBeVisible();
  await file.getByRole('checkbox').check();
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  await expect(page).toHaveURL(/\/jobs\/[^/?]+/);
  const sourceId = new URL(page.url()).pathname.split('/').at(-1)!;
  const commitRoute = '**/api/search-views/*/commit';
  let acceptedRequest: unknown;
  let acceptedReceipt: Schema<'CommitSearchViewSelectionResponseDto'> | undefined;
  let issuingView: string | undefined;
  await page.route(commitRoute, async route => {
    acceptedRequest = route.request().postDataJSON();
    issuingView = new URL(route.request().url()).pathname.split('/')[3];
    const response = await route.fetch();
    acceptedReceipt = await response.json() as Schema<'CommitSearchViewSelectionResponseDto'>;
    await route.abort();
  });
  await page.getByRole('button', { name: 'Download 1', exact: true }).click();
  const retry = page.getByRole('button', { name: 'Retry download request', exact: true });
  await expect(retry).toBeEnabled();
  expect(acceptedReceipt?.submittedCount).toBe(1);
  await page.unroute(commitRoute);
  await daemon.command('expire-search-views');
  expect((await page.request.get(`/api/search-views/${issuingView}`)).status()).toBe(404);
  const replayed = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname.endsWith('/commit'));
  await retry.click();
  const replay = await replayed;
  expect(replay.ok(), await replay.text()).toBe(true);
  expect(replay.request().postDataJSON()).toEqual(acceptedRequest);
  expect(await replay.json()).toEqual(acceptedReceipt);
  await expect(page.locator('.app-notification')).toContainText('1 download requested');
  await page.goto('/downloads');
  await expect(page.locator('.page')).toContainText('Fixture song.txt');
  await expect(page.getByLabel('50% complete', { exact: true }).first()).toBeVisible();
  await daemon.command('release-download');
  await expect(page.getByRole('button', { name: 'Complete', exact: true })).toBeVisible();
  const timelineResponse = await page.request.get('/api/transfers?direction=Download&limit=100');
  expect(timelineResponse.ok(), await timelineResponse.text()).toBe(true);
  const timeline = await timelineResponse.json() as Schema<'TransferTimelinePageDto'>;
  expect(timeline.items).toHaveLength(1);
  const completed = timeline.items.find(item => item.identity.filename?.endsWith('Fixture song.txt'));
  expect(completed?.status.terminalOutcome).toBe('Succeeded');
  expect(completed?.status.localPath).toBeTruthy();
  const bytes = await readFile(completed!.status.localPath!);
  expect(bytes).toHaveLength(128);
  expect(bytes.every((byte) => byte === 0)).toBe(true);
  await expect(page.getByRole('button', { name: 'Complete', exact: true })).toBeVisible();
  await page.reload();
  await expect(page.locator('.page')).toContainText('Fixture song.txt');
  await expect(page.getByRole('button', { name: 'Complete', exact: true })).toBeVisible();
  await page.getByRole('navigation', { name: 'Primary navigation' })
    .getByRole('button', { name: 'Searches' }).click();
  const reopened = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname === `/api/jobs/${sourceId}/search-views`);
  await page.locator('.search-history-row:not(.automatic-history-row)').filter({ hasText: 'Fixture' })
    .locator('.search-history-open').click();
  let cached = await (await reopened).json() as Schema<'SearchViewSummaryDto'>;
  await expect(page.locator('.folder-file-row').filter({ hasText: 'Fixture song.txt' })).toBeVisible();
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  const filteredAgain = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
    && new URL(response.url()).pathname === `/api/jobs/${sourceId}/search-views`
    && response.request().postDataJSON().filterText === 'song');
  await page.getByRole('textbox', { name: 'Filter search results', exact: true }).fill('song');
  await filteredAgain;
  await page.clock.install();
  const lifetime = page.waitForResponse(response => response.ok() && response.url().endsWith('/lifetime'));
  await file.getByRole('checkbox').check();
  const { remainingMilliseconds } = await (await lifetime).json() as Schema<'SearchViewRevisionLifetimeDto'>;
  const download = page.getByRole('button', { name: 'Download 1', exact: true });
  await expect(download).toBeEnabled();
  await daemon.command('expire-search-views');
  await page.clock.fastForward(Number(remainingMilliseconds) + 1);
  const expired = page.getByRole('alert').filter({ hasText: 'Results expired' });
  await expect(expired).toContainText('selection will be cleared');
  await expect(download).toBeDisabled();
  await expect(file.locator('input[type=checkbox]:enabled')).toHaveCount(0);
  await page.getByLabel('Sort', { exact: true }).selectOption('speed');
  await page.setViewportSize({ width: 390, height: 900 });
  const expiredBounds = await expired.boundingBox();
  expect(expiredBounds?.x).toBeGreaterThanOrEqual(0);
  expect(expiredBounds!.x + expiredBounds!.width).toBeLessThanOrEqual(390);
  const reloaded = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname === `/api/jobs/${sourceId}/search-views`);
  await expired.getByRole('button', { name: 'Reload results', exact: true }).click();
  cached = await (await reloaded).json() as Schema<'SearchViewSummaryDto'>;
  await page.setViewportSize({ width: 1280, height: 720 });
  await expect(file).toBeVisible();
  await expect(file.getByRole('checkbox')).not.toBeChecked();
  await expect(page.getByRole('textbox', { name: 'Filter search results', exact: true })).toHaveValue('song');
  await expect(page.getByLabel('Sort', { exact: true })).toHaveValue('speed');
  await expect(page).toHaveURL(new RegExp(`/jobs/${sourceId}(?:[?]|$)`));
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  // With no selection at stake, an expired view rebuilds itself without asking.
  await daemon.command('expire-search-views');
  const rebuilt = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
    && new URL(response.url()).pathname === `/api/jobs/${sourceId}/search-views`);
  await page.getByLabel('Sort', { exact: true }).selectOption('relevance');
  await page.clock.fastForward(350);
  cached = await (await rebuilt).json() as Schema<'SearchViewSummaryDto'>;
  await expect(file).toBeVisible();
  await expect(expired).toHaveCount(0);
  const cachedSummary = await (await page.request.get(`/api/search-views/${cached.viewId}`)).json() as Schema<'SearchViewSummaryDto'>;
  await daemon.command(`prune-search-results:${sourceId}`);
  // An active read snapshot stays usable when only its raw source is pruned.
  const retainedResponse = await page.request.get(
    `/api/search-views/${cached.viewId}/directories?revision=${cachedSummary.revision}&limit=100`);
  expect(retainedResponse.ok(), await retainedResponse.text()).toBe(true);
  const retained = await retainedResponse.json() as Schema<'SearchViewPageDtoOfSearchViewDirectoryDto'>;
  expect(retained.items).toHaveLength(1);
  expect(retained.revision.retentionState).toBe('Complete');
  await expect(file).toBeVisible();

  const prunedCreation = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname === `/api/jobs/${sourceId}/search-views`);
  await page.reload();
  await prunedCreation;
  await expect(page.locator('.search-results-empty')).toContainText('Search results removed');
  await expect(page.locator('.search-results-empty')).toContainText('Search again');
  await expect(page.locator('.search-results-empty')).not.toContainText('without a match');
  await expect(page.locator('.search-results-summary')).not.toContainText('0 files');
  await expect(page.locator('.folder-file-row')).toHaveCount(0);
  // The list marks the search too, before it is opened.
  await page.goto('/jobs');
  await expect(page.locator(`[data-testid="job-row"][data-keyboard-item="${sourceId}"] .results-removed`)).toBeVisible();
  await page.goto(`/jobs/${sourceId}`);

  await page.getByRole('button', { name: 'Search again', exact: true }).click();
  await expect(page).not.toHaveURL(new RegExp(`/jobs/${sourceId}(?:[?]|$)`));
  await expect(file).toBeVisible();
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  await page.getByRole('navigation', { name: 'Primary navigation' })
    .getByRole('button', { name: 'Overview' }).click();
  await expect(page.getByTestId('overview-downloaded')).toContainText('128 B');
});
test('retrieves complete folder contents with retry while preserving selection', async ({ page, daemon }) => {
  await daemon.command('directory-selection-search');
  let childPageRequests = 0;
  page.on('request', request => {
    if (/\/directories\/[^/]+\/files$/.test(new URL(request.url()).pathname)) childPageRequests += 1;
  });
  await page.goto('/jobs');
  expect(await page.evaluate(() => typeof crypto.randomUUID)).toBe('undefined');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture txt');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-file-row')).toHaveCount(2);
  expect(childPageRequests).toBe(0);
  const selected = page.locator('.folder-file-row').filter({ has: page.getByText('Selected.txt', { exact: true }) }).getByRole('checkbox');
  await selected.check();
  const jobList = await page.context().newPage();
  await jobList.goto('/jobs');
  await expect(jobList.locator('.search-history-row')).toHaveCount(1);
  // Opening the Jobs tab focused it. Return to the results like a user would;
  // background tabs throttle animation frames and make actionability checks slow.
  await page.bringToFront();
  const route = '**/api/search-views/*/directories/retrieve';
  let acceptedJobId: string | null = null;
  let originalRequest: unknown = null;
  await page.route(route, async request => {
    originalRequest = request.request().postDataJSON();
    const accepted = await request.fetch();
    acceptedJobId = (await accepted.json() as Schema<'JobSummaryDto'>).jobId ?? null;
    await request.abort();
  });
  await page.getByRole('button', { name: 'Load all files in this folder', exact: true }).click();
  const retry = page.getByRole('button', { name: 'Retry loading all files in this folder', exact: true });
  await expect(retry).toBeVisible();
  expect(acceptedJobId).toBeTruthy();
  await page.unroute(route);
  const retrieved = page.waitForResponse(response => response.request().method() === 'POST'
    && /\/directories\/retrieve$/.test(new URL(response.url()).pathname) && response.ok());
  await retry.click();
  const retrievalResponse = await retrieved;
  expect(retrievalResponse.request().postDataJSON()).toEqual(originalRequest);
  const retrieval = await retrievalResponse.json() as Schema<'JobSummaryDto'>;
  expect(retrieval.jobId).toBe(acceptedJobId);
  await expect(page.getByLabel('Full folder loaded', { exact: true })).toBeVisible();
  await expect(page.locator('.folder-file-row')).toHaveCount(5);
  await expect(page.locator('.folder-file-count strong')).toHaveText('5');
  await expect(page.getByText('Selection from earlier results', { exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeVisible();
  await expect(page.locator('.folder-file-row').filter({ hasText: 'DeepTwo.txt' })).toBeVisible();
  await expect(page.locator('.folder-subfolder-row')).toHaveCount(2);
  await page.getByRole('button', { name: 'Deselect all', exact: true }).click();
  await selected.check();
  const nested = page.getByRole('checkbox', { name: 'Select all matching files in Nested', exact: true });
  await nested.check();
  await expect(page.getByRole('button', { name: 'Download 4', exact: true })).toBeVisible();
  await nested.uncheck();
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeVisible();
  await page.getByRole('checkbox', { name: 'Select all files in Fixture', exact: true }).check();
  await expect(page.getByRole('button', { name: 'Download 5', exact: true })).toBeVisible();
  // Retrieval remains observable directly, but is not a separate main-list task.
  await expect(jobList.locator('.search-history-row')).toHaveCount(1);
  await expect(jobList.locator('.search-history-row')).not.toContainText('Retrieve Folder');
  await jobList.close();
  await page.goto('/jobs');
  await expect(page.locator('.search-history-row')).toHaveCount(1);
  await expect(page.locator('.search-history-row')).not.toContainText('Retrieve Folder');
  const ordinary = await page.request.get('/api/jobs?excludeKinds=RetrieveFolder');
  expect((await ordinary.json() as Schema<'PageDtoOfJobSummaryDto'>).items).toHaveLength(1);
  const all = await page.request.get('/api/jobs');
  expect((await all.json() as Schema<'PageDtoOfJobSummaryDto'>).items.some(job => job.jobId === retrieval.jobId)).toBe(true);
  await page.goto(`/jobs/${retrieval.jobId}`);
  const info = page.getByTestId('job-info-card');
  const facts = info.getByTestId('job-fact');
  await expect(info.getByTestId('job-count')).toHaveText(['3 new files']);
  await expect(facts.locator('dt')).toHaveText(['From', 'Folder']);
  await expect(facts.locator('dd')).toHaveText(['fixture-peer', 'Fixture']);
  await page.reload();
  await expect(facts.locator('dd')).toHaveText(['fixture-peer', 'Fixture']);
  await facts.getByRole('button', { name: 'Actions for fixture-peer', exact: true }).click();
  await page.getByRole('menuitem', { name: 'Files', exact: true }).click();
  await expect(page).toHaveURL(/\/shares\/fixture-peer$/);
});

test('downloads a File Search subfolder with a path rule that follows live arrivals and a file exclusion', async ({ page, daemon }) => {
  await page.setViewportSize({ width: 390, height: 900 });
  await daemon.command('directory-selection-search');
  await daemon.command('staged-search');
  let retrievalRequests = 0, searchRequests = 0;
  const countRevisions: number[] = [];
  page.on('request', request => {
    if (request.method() === 'POST'
      && /\/directories\/retrieve$/.test(new URL(request.url()).pathname)) retrievalRequests += 1;
    if (request.method() === 'POST' && new URL(request.url()).pathname === '/api/jobs') searchRequests++;
    if (request.method() === 'POST' && new URL(request.url()).pathname.endsWith('/selection-counts'))
      countRevisions.push(Number(request.postDataJSON().revision));
  });
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture txt');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-file-row')).toHaveCount(2);
  await page.getByRole('button', { name: 'Load all files in this folder', exact: true }).click();
  await expect(page.locator('.folder-file-row')).toHaveCount(5);
  const subfolders = page.locator('.folder-subfolder-row');
  await expect(subfolders).toHaveCount(2);
  await expect(subfolders.locator('.folder-subfolder-path')).toHaveText(['Nested', 'Deep']);
  await expect(subfolders.locator('.folder-subfolder-count')).toHaveText(['3 files', '2 files']);

    const workspace = await page.locator('.workspace').boundingBox();
    const content = await page.locator('.page-content').boundingBox();
    const card = await page.locator('.folder-item-card').boundingBox();
    expect(workspace).not.toBeNull();
    expect(content).not.toBeNull();
    expect(card).not.toBeNull();
    expect(content!.x + content!.width).toBeLessThanOrEqual(workspace!.x + workspace!.width + 1);
    expect(card!.x + card!.width).toBeLessThanOrEqual(390);
    const parent = await subfolders.nth(0).locator('.folder-subfolder-path').boundingBox();
    const child = await subfolders.nth(1).locator('.folder-subfolder-path').boundingBox();
    expect(parent).not.toBeNull();
    expect(child).not.toBeNull();
    expect(child!.x).toBeGreaterThan(parent!.x + 10);

  const nested = page.getByRole('checkbox', { name: 'Select all matching files in Nested', exact: true });
  await nested.check();
  await expect(page.getByRole('button', { name: 'Download 3', exact: true })).toBeVisible();

  await sortWithoutCreatingView(page, 'name', 'DirectoryNameAscending');
  await expect(page.locator('.folder-file-row')).toHaveCount(5);
  await expect(page.getByLabel('Full folder loaded', { exact: true })).toBeVisible();
  await expect(nested).toBeChecked();
  await expect(page.getByRole('button', { name: 'Download 3', exact: true })).toBeEnabled();
  expect(retrievalRequests).toBe(1);
  const excluded = page.locator('.folder-file-row').filter({ hasText: 'DeepTwo.txt' }).getByRole('checkbox');
  await excluded.uncheck();
  await expect(nested).toBeChecked({ indeterminate: true });
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  const panel = page.getByRole('region', { name: "This search's settings" });
  const noMatches = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
    && response.request().postDataJSON()?.refinementSettings?.necessaryCond?.formats?.replace?.includes('pdf'));
  await panel.getByRole('button', { name: 'PDF', exact: true }).click();
  await noMatches;
  await expect(page.locator('.folder-item-card')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toHaveCount(0);
  const restored = page.waitForResponse(response => response.ok() && response.request().method() === 'POST'
    && /\/api\/jobs\/[^/]+\/search-views$/.test(new URL(response.url()).pathname)
    && JSON.stringify(response.request().postDataJSON()?.refinementSettings?.necessaryCond?.formats?.replace) === '["txt"]');
  await panel.getByRole('button', { name: 'Custom…', exact: true }).click();
  await panel.getByRole('textbox', { name: 'Comma-separated required formats', exact: true }).fill('txt');
  const restoredView = await (await restored).json() as Schema<'SearchViewSummaryDto'>;
  await page.keyboard.press('Escape');
  await expect(page.locator('.folder-file-row')).toHaveCount(5);
  await expect(excluded).not.toBeChecked();
  await expect(nested).toBeChecked({ indeterminate: true });
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await expect(page.getByLabel('Full folder loaded', { exact: true })).toBeVisible();
  expect(retrievalRequests).toBe(1);

  // The selection follows the live results: a file arriving inside the selected
  // path joins it, one arriving beside it does not, and the exclusion holds.
  // The callback is still live: no completion-dependent projection is allowed.
  await daemon.command('next-search-batch');
  await expect(page.locator('.folder-file-row')).toHaveCount(7);
  await expect(page.locator('.search-results-summary .search-status-badge')).toBeVisible();
  await expect(page.getByText('Selection from earlier results', { exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Download 3', exact: true })).toBeEnabled();
  await expect(page.locator('.folder-file-row').filter({ hasText: 'LateNested.txt' }).getByRole('checkbox')).toBeChecked();
  await expect(page.locator('.folder-file-row').filter({ hasText: 'LateRoot.txt' }).getByRole('checkbox')).not.toBeChecked();
  await expect(excluded).not.toBeChecked();
  const liveSummaryResponse = await page.request.get(`/api/search-views/${restoredView.viewId}`);
  expect(liveSummaryResponse.ok()).toBe(true);
  const liveSummary = await liveSummaryResponse.json() as Schema<'SearchViewSummaryDto'>;
  expect(liveSummary.isComplete).toBe(false);
  expect(Number(liveSummary.counters.publicFileCount)).toBe(4);
  expect(Number(liveSummary.counters.projectedFileCount)).toBe(4);
  expect(Number(liveSummary.counters.projectedPublicFileCount)).toBe(4);
  expect(Number(liveSummary.counters.topLevelItemCount)).toBe(1);
  // Projection counters describe search hits; retrieved totals include the
  // extra folder contents. Both facts stay authoritative and distinct.
  async function directoryAt(revision: number) {
    const response = await page.request.get(`/api/search-views/${restoredView.viewId}/directories?revision=${revision}&limit=100`);
    expect(response.ok()).toBe(true);
    const pageValue = await response.json() as Schema<'SearchViewPageDtoOfSearchViewDirectoryDto'>;
    expect(pageValue.items).toHaveLength(1);
    return pageValue.items[0]!;
  }
  const liveDirectory = await directoryAt(liveSummary.revision);
  expect(Number(liveDirectory.publicMatchingFileCount)).toBe(4);
  expect(Number(liveDirectory.publicMatchingBytes)).toBe(512);
  expect(Number(liveDirectory.retrievedFileCount)).toBe(7);
  expect(Number(liveDirectory.retrievedBytes)).toBe(896);
  expect(liveDirectory.initialFiles?.items).toHaveLength(7);
  await expect(page.locator('.search-results-summary')).toContainText('4 files');
  await daemon.command('finish-search');
  await expect(page.locator('.search-results-summary')).toBeVisible();
  await expect(page.locator('.search-results-summary .search-status-badge')).toHaveCount(0);
  await expect(page.locator('.search-results-summary')).toContainText('4 files');
  const completedSummaryResponse = await page.request.get(`/api/search-views/${restoredView.viewId}`);
  expect(completedSummaryResponse.ok()).toBe(true);
  const completedSummary = await completedSummaryResponse.json() as Schema<'SearchViewSummaryDto'>;
  expect(completedSummary.isComplete).toBe(true);
  expect(completedSummary.counters).toEqual(liveSummary.counters);
  const completedDirectory = await directoryAt(completedSummary.revision);
  expect(completedDirectory.publicMatchingFileCount).toBe(liveDirectory.publicMatchingFileCount);
  expect(completedDirectory.publicMatchingBytes).toBe(liveDirectory.publicMatchingBytes);
  expect(completedDirectory.retrievedFileCount).toBe(liveDirectory.retrievedFileCount);
  expect(completedDirectory.retrievedBytes).toBe(liveDirectory.retrievedBytes);
  expect(completedDirectory.initialFiles?.items.map(item => item.ref).sort())
    .toEqual(liveDirectory.initialFiles?.items.map(item => item.ref).sort());
  await expect(page.getByRole('button', { name: 'Download 3', exact: true })).toBeEnabled();
  expect(retrievalRequests).toBe(1);
  expect(searchRequests).toBe(1);
  expect(countRevisions, 'Unpublished projections cannot provide a useful selection count.').not.toContain(0);
  const committed = page.waitForRequest(request => request.method() === 'POST'
    && /\/api\/search-views\/[^/]+\/commit$/.test(new URL(request.url()).pathname));
  await page.getByRole('button', { name: 'Download 3', exact: true }).click();
  const body = (await committed).postDataJSON();
  expect(new URL((await committed).url()).pathname).toBe(`/api/search-views/${restoredView.viewId}/commit`);
  expect(body.selection.mode).toBe('Only');
  expect(body.directoryPathRules).toEqual(expect.arrayContaining([
    expect.objectContaining({ relativePath: 'Nested', selected: true }),
  ]));
  await expect(page.locator('.app-notification')).toContainText('3 downloads requested');
  await page.goto('/downloads');
  await expect(page.locator('.page')).toContainText('Nested.txt');
  await expect(page.locator('.page')).toContainText('DeepOne.txt');
  await expect(page.locator('.page')).toContainText('LateNested.txt');
  await expect(page.locator('.page')).not.toContainText('DeepTwo.txt');
  await expect(page.locator('.page')).not.toContainText('LateRoot.txt');
  await expect(page.locator('.page')).not.toContainText('Selected.txt');
  await expect(page.locator('.page')).not.toContainText('Unselected.txt');
  await expect(page.locator('.folder-file-state.complete')).toHaveCount(3);
  const transfersResponse = await page.request.get('/api/transfers?direction=Download&limit=100');
  expect(transfersResponse.ok(), await transfersResponse.text()).toBe(true);
  const transfers = (await transfersResponse.json() as Schema<'TransferTimelinePageDto'>).items;
  expect(transfers.map(item => `${item.identity.username}:${item.status.terminalOutcome}:${item.identity.filename}`).sort()).toEqual([
    'fixture-peer:Succeeded:Fixture\\Nested\\Deep\\DeepOne.txt',
    'fixture-peer:Succeeded:Fixture\\Nested\\LateNested.txt',
    'fixture-peer:Succeeded:Fixture\\Nested\\Nested.txt',
  ].sort());
  for (const transfer of transfers) expect((await stat(transfer.status.localPath!)).size).toBe(128);
});

test('navigates result pages by keyboard without stealing editing or modal controls', async ({ page, daemon }) => {
  await daemon.command('rich-group-search');
  // Exercise real server cursors with a small fixture, rather than creating a
  // load test merely to cross the production page size.
  await page.route('**/api/search-views/*/track-groups?*', route => {
    const url = new URL(route.request().url());
    url.searchParams.set('limit', '1');
    return route.continue({ url: url.toString() });
  });
  await page.goto('/');
  const input = page.locator('#global-search-simple');
  await input.fill('2');
  await input.press('ArrowDown');
  await expect(page.getByRole('heading', { name: 'Overview', exact: true })).toBeVisible();
  await input.blur();
  await page.keyboard.press('2');
  await expect(page.getByRole('heading', { name: 'Searches', exact: true })).toBeVisible();
  await page.getByTestId('new-job').click();
  await page.keyboard.press('1');
  await expect(page.getByRole('heading', { name: 'Searches', exact: true })).toBeVisible();
  await page.keyboard.press('Escape');
  await chooseSearchMode(page, 'Song Groups');
  await input.fill('Fixture');
  await page.getByRole('button', { name: 'split', exact: true }).click();
  await page.locator('#global-search-artist').press('Enter');
  const groups = page.locator('.group-results-list > .group-result-group');
  await expect(groups).toHaveCount(1);
  await expect(page.getByRole('button', { name: 'Filtering', exact: true })).toBeEnabled();
  await page.locator('#global-search-artist').blur();
  await page.keyboard.press('ArrowDown');
  await expect(groups.first()).toBeFocused();
  await page.keyboard.press('Space');
  await expect(groups.first()).toHaveClass(/selected/);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  await page.keyboard.press('Escape');
  await expect(groups.first()).not.toHaveClass(/keyboard-current/);
  await expect(groups.first()).toHaveClass(/selected/);
  await page.keyboard.press('ArrowDown');
  await expect(groups.first()).toHaveClass(/keyboard-current/);
  // A group's title is selectable; selecting it does not toggle the group.
  expect(await selectByDragging(page, groups.first().locator('.group-result-title strong'))).not.toBe('');
  await expect(groups.first()).toHaveClass(/selected/);
  await page.locator('.search-results-heading h1').click();
  await expect(groups.first()).not.toHaveClass(/keyboard-current/);
  await expect(groups.first()).toHaveClass(/selected/);
  // Down from the results filter enters the results; Up from the first returns to it.
  const resultsFilter = page.getByRole('textbox', { name: 'Filter search results', exact: true });
  await resultsFilter.focus();
  await page.keyboard.press('ArrowDown');
  await expect(groups.first()).toHaveClass(/keyboard-current/);
  await page.keyboard.press('ArrowUp');
  await expect(resultsFilter).toBeFocused();
  await resultsFilter.blur();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Tab');
  await expect(groups.first().locator('.group-header-select-button')).toBeFocused();
  // Enter on the header toggle toggles it; it must not submit the download.
  let commits = 0;
  page.on('request', request => { if (new URL(request.url()).pathname.endsWith('/commit')) commits++; });
  await page.keyboard.press('Enter');
  await expect(groups.first()).not.toHaveClass(/selected/);
  expect(commits).toBe(0);
  await page.keyboard.press('Shift+ArrowDown');
  await expect(groups).toHaveCount(2);
  await expect(groups.nth(1)).toBeFocused();
  await expect(groups.locator('.group-header-select-button[aria-pressed="true"]')).toHaveCount(2);
  await page.keyboard.press('Shift+ArrowUp');
  await expect(groups.first()).toBeFocused();
  await expect(groups.locator('.group-header-select-button[aria-pressed="true"]')).toHaveCount(1);
  await page.keyboard.press('Space');
  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Space');
  await expect(groups.first()).not.toHaveClass(/selected/);
  await page.keyboard.press('Escape');
  await page.getByTestId('detail-back').click();
  await expect(page.locator('.search-history-open')).toBeVisible();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.search-history-open')).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(page.locator('.search-history-row.keyboard-current')).toHaveCount(0);
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(groups.first()).toBeVisible();
});

test('retrieves selected folders with R and downloads only with Ctrl+Enter', async ({ page, daemon }) => {
  await daemon.command('directory-selection-search');
  await page.goto('/jobs');
  await chooseFileSearch(page);
  await page.locator('#global-search-simple').fill('Fixture txt');
  await page.locator('#global-search-simple').press('Enter');
  const folder = page.locator('.folder-item-card');
  await expect(folder.locator('.folder-file-row')).toHaveCount(2);
  await expect(page.getByRole('button', { name: 'Filtering', exact: true })).toBeEnabled();
  const files = folder.locator('.folder-file-row');
  await files.first().click();
  await files.last().click({ modifiers: ['Shift'] });
  await expect(files.locator('input:checked')).toHaveCount(2);
  await page.keyboard.press('Shift+ArrowUp');
  await expect(files.locator('input:checked')).toHaveCount(1);
  await page.locator('.floating-deselect-action').click();
  await folder.focus();
  await page.keyboard.press('Space');
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await page.keyboard.press('R');
  await expect(page.getByLabel('Full folder loaded', { exact: true })).toBeVisible();
  await expect(folder.locator('.folder-file-row')).toHaveCount(5);
  // Explicitly select the refreshed snapshot, including the newly retrieved files.
  await page.getByRole('button', { name: 'Deselect all', exact: true }).click();
  const checks = files.getByRole('checkbox');
  await files.nth(0).click();
  await files.nth(1).click();
  await expect(checks.nth(0)).toBeChecked();
  await expect(checks.nth(1)).toBeChecked();
  await files.nth(1).click();
  await expect(checks.nth(1)).not.toBeChecked();
  await files.nth(2).click();
  await checks.nth(4).click({ modifiers: ['Shift'] });
  await expect(files.locator('input:checked')).toHaveCount(4);
  await expect(checks.nth(1)).not.toBeChecked();
  await checks.nth(2).click({ modifiers: ['Shift'] });
  await expect(files.locator('input:checked')).toHaveCount(2);
  await expect(checks.nth(0)).toBeChecked();
  await checks.nth(3).check();
  await checks.nth(4).check();
  await page.keyboard.press('Shift+ArrowUp');
  await expect(checks.nth(4)).not.toBeChecked();
  await expect(checks.nth(3)).toBeChecked();
  await page.keyboard.press('Shift+ArrowUp');
  await expect(checks.nth(3)).not.toBeChecked();
  await expect(checks.nth(2)).toBeChecked();
  await expect(checks.nth(0)).toBeChecked();
  await page.keyboard.press('Shift+ArrowDown');
  await expect(checks.nth(3)).toBeChecked();
  await expect(checks.nth(4)).not.toBeChecked();
  await folder.focus();
  await page.keyboard.press('Space');
  await expect(page.getByRole('button', { name: 'Download 5', exact: true })).toBeEnabled();
  let commits = 0;
  page.on('request', request => { if (new URL(request.url()).pathname.endsWith('/commit')) commits++; });
  await page.keyboard.press('Enter');
  await expect(folder).toBeFocused();
  expect(commits).toBe(0);
  const accepted = page.waitForResponse(response => response.request().method() === 'POST'
    && new URL(response.url()).pathname.endsWith('/commit'));
  await page.getByRole('button', { name: 'Download 5', exact: true }).focus();
  await page.keyboard.press('Control+Enter');
  expect((await accepted).ok()).toBe(true);
  await expect(page.getByTestId('open-download-job')).toBeVisible();
  expect(commits).toBe(1);
});
