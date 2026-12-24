# Agent Packages and Node versions

Agent tasks can be implemented in PowerShell or Node. The agent ships with multiple versions of Node that tasks can target.

As new Node versions are released, [tasks](https://github.com/microsoft/azure-pipelines-tasks) are updated to use new Node versions. The runtimes are included with the agent.

As Node versions exit out of the upstream maintenance window, some Pipelines tasks still depend on it. Azure DevOps updates supported tasks to a supported Node version. Third party tasks may still need older Node versions to run.

Starting with agent version 5.283.0, `vsts-agent` no longer bundles Node 6, 10, or 16, and `pipelines-agent` no longer bundles Node 20. Bundled runners depend on platform availability.

These changes apply across Azure DevOps Services when a release containing them is marked **Latest** on the [releases page](https://github.com/microsoft/azure-pipelines-agent/releases). The rollout target for agents 5.283.1 and 5.284.0 is **January 20, 2027** (tentative).

| Packages | Bundled Node versions | Description | Azure DevOps Services rollout (tentative) |
|----------|-----------------------|-------------|-------------------------------------------|
| `vsts-agent-*` | 20, 24 | Node 20 remains for backward compatibility; use Node 24 for tasks. | January 20, 2027, when marked **Latest** |
| `pipelines-agent-*` | 24 | Only Node 24 is bundled. | January 20, 2027, when marked **Latest** |

Missing runners are not downloaded automatically. Tasks that still require an older runner can use a manually installed runner at the expected agent path.
Node 20 is end-of-life. With the EOL policy disabled, `AGENT_WARN_ON_NODE20_TASK=true` enables a retirement warning when Node 20 is selected. Task maintainers should migrate to Node 24.
See [Node task runners](noderunner.md) for migration and manual compatibility paths.

Set `AGENT_RESTRICT_EOL_NODE_VERSIONS=true` to select Node 24 for agent-managed Node task runners. If Node 24 is unavailable or incompatible, selection fails without falling back to Node 20. An explicitly configured custom Node path can override this policy. With the policy disabled, tasks are not automatically upgraded to Node 24. Without an explicit override, a Node 20 task fails if its runner is missing or incompatible. Manually installed Node 6, 10, and 16 runners remain available to tasks authored for those handlers.

Node 24 has no official build for Windows x86 or Linux ARM32, so no `pipelines-agent` package is produced for these platforms. The `vsts-agent` package remains available for them; migrate to an operating system and architecture supported by Node 24.
