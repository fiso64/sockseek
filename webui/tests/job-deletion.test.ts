import { jobSummary } from './job-fixture';
import { expect, it } from 'vitest';
import { canDeleteSubmission } from '../src/domains/jobs/deletion';

it('only offers whole-submission deletion on identified terminal user roots', () => {
  const root = jobSummary({ jobId: 'root', display: { submissionId: 'submission', role: 'UserRoot' }, lifecycle: { lifecycleState: 'Terminal' } });
  expect(canDeleteSubmission(root)).toBe(true);
  expect(canDeleteSubmission(jobSummary({ relationships: { parentJobId: 'parent' } }, root))).toBe(false);
  expect(canDeleteSubmission(jobSummary({ display: { role: 'SemanticResult' } }, root))).toBe(false);
  expect(canDeleteSubmission(jobSummary({ lifecycle: { lifecycleState: 'Running' } }, root))).toBe(false);
  expect(canDeleteSubmission(jobSummary({ display: { submissionId: null } }, root))).toBe(false);
});
