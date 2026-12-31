# Node task runners

Agent tasks can be implemented in PowerShell or Node. Use Node 24 as the runner for Node-based tasks.

## Node runner support

The package changes below start with agent version 5.283.0 and apply across Azure DevOps Services when a release containing them is marked **Latest** on the [releases page](https://github.com/microsoft/azure-pipelines-agent/releases). The rollout target for agents 5.283.1 and 5.284.0 is **January 20, 2027** (tentative).

| Node version | Package changes | Azure DevOps Services rollout (tentative) |
|--------------|-----------------|-------------------------------------------|
| 6, 10, 16 | Removed from `vsts-agent` and no longer downloaded automatically. [Manual installation](#manual-runner-installation-paths) is still possible. | January 20, 2027, when marked **Latest** |
| 20 | Removed from `pipelines-agent`. | January 20, 2027, when marked **Latest** |
| 24 | Recommended; the only runner bundled in `pipelines-agent`. | January 20, 2027, when marked **Latest** |

The `pipelines-agent` package is not produced for Windows x86 or Linux ARM32, where Node 24 has no official build.
Container startup uses Node 24 when the agent's Node 20 runner is absent; the container image must support that runtime or provide its own Node.js through the `com.azure.dev.pipelines.agent.handler.node.path` image label.
See [Agent packages and Node versions](agentpackages.md) for the runtimes included in each package.

The agent no longer downloads or copies the legacy `vso-task-lib` compatibility library for TFS 2015 tasks. Tasks must provide their own dependencies.

For the Node runner deprecation and removal schedule, see [Node.js runners in Azure Pipelines Agent](https://learn.microsoft.com/en-us/azure/devops/pipelines/agents/nodejs-runners?view=azure-devops).

## Migrate tasks to Node 24

Follow the [Node 24 migration guide](https://github.com/microsoft/azure-pipelines-tasks/blob/master/docs/migrateNode24.md) to upgrade your tasks.

## Manual runner installation paths

The agent uses the following executable paths for legacy runners, relative to the agent's installation directory:

| Runner | Windows | Linux / macOS |
|--------|---------|---------------|
| Node 6 | `externals\node\bin\node.exe` | `externals/node/bin/node` |
| Node 10 | `externals\node10\bin\node.exe` | `externals/node10/bin/node` |
| Node 16 | `externals\node16\bin\node.exe` | `externals/node16/bin/node` |
| Node 20 | `externals\node20_1\bin\node.exe` | `externals/node20_1/bin/node` |

Use the matching Node major version for each folder. Installing a runner makes it available for task-handler selection; it does not force the agent to select it or bypass the end-of-life Node restriction policy. These runners are end-of-life, and installing them does not restore upstream support.

Use a binary compatible with the agent's operating system and architecture, and ensure the agent account can execute it. Keep the executable at the exact path above; placing it directly in the runner folder or leaving an archive's top-level directory in place will not work.
