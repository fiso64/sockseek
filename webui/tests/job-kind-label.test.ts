import { expect, test } from 'vitest';
import type { Schema } from '../src/api/types';
import { jobKindLabel } from '../src/domains/jobs/kind';

test.each([
  ['Song', 'Song'],
  ['Album', 'Album'],
  ['SongGroups', 'Song Groups'],
  ['AlbumGroups', 'Album Groups'],
  ['Extract', 'Import'],
  ['JobList', 'Job List'],
  ['RemoteFile', 'Remote File'],
  ['RemoteDirectory', 'Remote Directory'],
  ['RetrieveFolder', 'Retrieve Folder'],
  ['Generic', 'Generic'],
  ['Search', 'Search'],
] satisfies [Schema<'ServerJobKind'>, string][])(
  'presents %s as %s across jobs and review', (kind, label) => {
    expect(jobKindLabel(kind)).toBe(label);
  },
);
