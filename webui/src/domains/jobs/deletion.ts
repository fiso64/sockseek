import type { JobSummaryDto } from '../../api/types';

export function canDeleteSubmission(job: JobSummaryDto): boolean {
  return Boolean(job.display.submissionId && job.jobId && !job.relationships.parentJobId
    && job.display.role === 'UserRoot' && job.lifecycle.lifecycleState === 'Terminal');
}
