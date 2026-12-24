# Agent release pipeline

Run `.vsts.release.yml` manually from `master` or an existing branch named
`releases/<major>.<minor>.<patch>`, for example `releases/5.283.1`.
Each version component must contain one to three decimal digits (0-999);
prefixes such as `v` and prerelease suffixes are not accepted.

Set **Version** to the new agent version. The pipeline always creates a new
`releases/<Version>` branch from the selected run's source commit, updates
`src/agentversion` and release notes there, and builds and publishes that branch.
For example, select `releases/5.283.1` and Version `5.283.2` to create
`releases/5.283.2` from it. The requested version must differ from the source
branch version, and neither its release branch nor its GitHub release may already
exist. `createReleaseBranch.js` enforces these rules and fails before any build
starts. **Target framework** defaults to `net10.0`, the only allowed value in
this release pipeline. Use major version 5 for manual releases.

Release notes list the pull requests since the previous release: the source
branch's `v<version>` tag for a release branch, otherwise the newest release of
the same major version whose tag is an ancestor of the source commit (so hotfix
releases cut on other release branches are skipped). Release notes inherited
from the source branch are replaced, not appended to.

The pipeline runs the YAML and scripts from the selected source branch. Release
branches created before release-branch support was added still contain the
master-only pipeline, which builds the source branch instead of the new release
branch. Before using such a branch as a source, cherry-pick the release-branch
support changes onto it.

**Build Stage Only** still allows building non-release branches without creating
a release and does not request a GitHub token. CI and PR validation runs never
write to GitHub: they create the
release branch as a dry run, build the triggering commit, and skip the GitHub
release.

Release runs authenticate to GitHub as a GitHub App with a short-lived token.
The jobs that mint the token reference the `ADOTA-GitHub-Release-App` variable
group, which provides `GitHubAppKeyVaultName`, `GitHubAppKeyName`, and
`GitHubAppClientId`. The release pipeline must be authorized to use that group.
Release branches created before this change still expect the old GitHub token
variable; cherry-pick this change onto such a branch before using it as a source.

Select **Skip GitHub release creation** to skip publishing the GitHub prerelease
and its `assets.json` attachment. It is off by default. The release branch and
Azure Blob package uploads are unchanged. The pipeline still opens Azure DevOps
rollout PRs unless **Release only for GitHub** is also selected.

Run the release script regression tests with Node.js 24+:

```shell
cd release
npm test
```

Tests mock GitHub, Azure DevOps, Git, and file writes. They do not create or publish remote releases.
