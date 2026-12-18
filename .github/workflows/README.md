# Workflows

`actions.lock` records the commit each action in these workflows resolves to, and GitHub checks it when a workflow runs.
After adding a workflow or changing a `uses:` line, run `gh actions-lock` at the repository root and commit the lockfile with the change.
It is a GitHub CLI extension: `gh extension install github/gh-actions-lock` ([GitHub's how-to](https://docs.github.com/en/actions/how-tos/secure-your-work/lock-workflow-dependencies)).
