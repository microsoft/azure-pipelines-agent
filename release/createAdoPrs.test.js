const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

function loadScript(env) {
    const gitCommands = [];
    const createdPRs = [];
    const authHandler = {};
    const getopt = {
        setHelp() { return this; },
        bindHelp() { return this; },
        parseSystem() { return { argv: ['5.282.4'], options: {} }; }
    };
    const mocks = {
        'node-getopt': { create: () => getopt },
        'azure-devops-node-api': {
            getBearerHandler(token) {
                assert.equal(token, env.AZURE_DEVOPS_ACCESS_TOKEN);
                return authHandler;
            },
            WebApi: class {
                constructor(url, handler) {
                    assert.equal(url, 'https://dev.azure.com/mseng');
                    assert.equal(handler, authHandler);
                }
                async getGitApi() {
                    return {
                        getPullRequests: async () => [],
                        createPullRequest: async (_, repo) => {
                            createdPRs.push(repo);
                            return { pullRequestId: createdPRs.length };
                        }
                    };
                }
            }
        },
        'azure-pipelines-task-lib/task': { TaskResult: { Failed: 'Failed' }, setResult() {} },
        fs: { mkdirSync() {}, readFileSync: () => '', writeFileSync() {}, existsSync: () => false, copyFileSync() {} },
        path,
        './util': {
            verifyMinimumNodeVersion() {},
            verifyMinimumGitVersion() {},
            fillAgentParameters() {},
            execInForeground(command) { gitCommands.push({ command, env: { ...env } }); }
        },
        got: { get: async () => ({ body: { sprint: '282' } }) }
    };
    const module = { exports: {} };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'createAdoPrs.js'), 'utf8'), {
        require: name => mocks[name],
        module,
        __dirname,
        console: { log() {} },
        process: { env }
    });
    return { run: () => module.exports.main(), gitCommands, createdPRs };
}

test('uses the service connection bearer token for Git and both rollout PRs', async () => {
    const token = 'dummy-service-connection-token';
    const script = loadScript({
        AZURE_DEVOPS_ACCESS_TOKEN: token,
        USERNAME: 'release-bot',
        USEREMAIL: 'release-bot@example.com',
        GIT_CONFIG_COUNT: '1',
        GIT_CONFIG_KEY_0: 'credential.helper',
        GIT_CONFIG_VALUE_0: ''
    });
    await script.run();

    const networkCommands = script.gitCommands.filter(({ command }) => /^git (clone|push) /.test(command));
    assert.equal(networkCommands.length, 4);
    for (const { command, env } of networkCommands) {
        assert.ok(!command.includes(token));
        assert.equal(env.GIT_CONFIG_COUNT, '2');
        assert.equal(env.GIT_CONFIG_KEY_0, 'credential.helper');
        assert.equal(env.GIT_CONFIG_KEY_1, 'http.https://dev.azure.com/mseng/.extraheader');
        assert.equal(env.GIT_CONFIG_VALUE_1, `Authorization: Bearer ${token}`);
    }
    assert.deepEqual(script.createdPRs, ['AzureDevOps', 'AzureDevOps.ConfigChange']);
});

test('fails before running Git when the service connection token is missing', async () => {
    const script = loadScript({});
    await assert.rejects(script.run(), /AZURE_DEVOPS_ACCESS_TOKEN/);
    assert.deepEqual(script.gitCommands, []);
});
