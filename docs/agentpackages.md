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

Node 24 has no official build for Windows x86 or Linux ARM32, so no `pipelines-agent` package is produced for these platforms. The `vsts-agent` package remains available for them; migrate to an operating system and architecture supported by Node 24.
