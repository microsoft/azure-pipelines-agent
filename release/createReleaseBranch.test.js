const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

function loadRelease({ branch = 'master', version = '5.283.2', targetCommitId = 'source-sha', existingBranch = false, releaseError = { status: 404 }, commits, gitError, releaseNotes = '\n## Agent Downloads\n', missingTags = [], releases = ['v5.283.0'], divergedTags = [], dryrun = false, env = { EDITOR: 'cat', GITHUB_TOKEN: 'app-token' } } = {}) {
    const commands = [];
    const writes = [];
    const comparisons = [];
    const queries = [];
    const graphqlDefaults = [];
    const options = { branch, targetCommitId, derivedFrom: 'lastMinorRelease', dryrun };
    const octokit = {
        repos: {
            async getReleaseByTag() {
                if (releaseError) {
                    throw releaseError;
                }
                return { data: {} };
            },
            async listReleases() {
                return { data: releases.map(tag_name => ({ tag_name, published_at: '2026-01-01' })) };
            },
            async compareCommits(args) {
                comparisons.push(args);
                if (missingTags.includes(args.base)) {
                    throw { status: 404 };
                }
                return { data: { status: divergedTags.includes(args.base) ? 'diverged' : 'ahead', commits: commits || [{ sha: targetCommitId }] } };
            }
        }
    };
    const getopt = {
        setHelp() { return this; },
        bindHelp() { return this; },
        parseSystem() { return { options, argv: [version] }; }
    };
    const mocks = {
        child_process: {
            execSync(command) {
                commands.push(command);
                if (gitError && command.includes('ls-remote')) {
                    throw gitError;
                }
                return command.includes('ls-remote') && existingBranch ? 'existing-sha' : '';
            }
        },
        fs: {
            readFileSync() { return releaseNotes; },
            writeFileSync(file, content) { writes.push({ file, content }); }
        },
        path,
        'azure-pipelines-task-lib/task': { TaskResult: { Failed: 'Failed' }, setResult() {} },
        './util': {
            verifyMinimumNodeVersion() {},
            verifyMinimumGitVersion() {},
            execInForeground(command) { commands.push(command); }
        },
        '@octokit/rest': { Octokit: function () { return octokit; } },
        '@octokit/graphql': { graphql: { defaults: defaults => {
            graphqlDefaults.push(defaults);
            return async query => {
                queries.push(query);
                return { repository: {} };
            };
        } } },
        'node-fetch': () => {},
        'node-getopt': { create: () => getopt }
    };
    const module = { exports: {} };
    const requireMock = name => {
        assert.ok(Object.hasOwn(mocks, name), `Unexpected dependency: ${name}`);
        return mocks[name];
    };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'createReleaseBranch.js'), 'utf8'), {
        require: requireMock,
        module,
        __dirname,
        console: { log() {}, error() {} },
        process: { env, exit(code) { throw new Error(`Unexpected process.exit(${code})`); } }
    });
    return { run: () => module.exports.main(), commands, writes, comparisons, queries, graphqlDefaults };
}

test('authenticates the PR lookup and push with the GitHub App token without exposing it', async () => {
    const release = loadRelease();
    await release.run();
    assert.equal(release.graphqlDefaults[0].headers.authorization, 'bearer app-token');
    const push = release.commands.find(command => command.includes(' push '));
    assert.match(push, /username=x-access-token/);
    assert.match(push, /password=\$GITHUB_TOKEN/);
    assert.ok(release.commands.every(command => !command.includes('app-token')));
});

test('fails before changing files when a release has no GitHub token', async () => {
    const release = loadRelease({ env: { EDITOR: 'cat' } });
    await assert.rejects(release.run, /GITHUB_TOKEN/);
    assert.equal(release.writes.length, 0);
    assert.equal(release.commands.length, 0);
});

test('a dry run without a GitHub token skips the PR lookup and makes no changes', async () => {
    const release = loadRelease({ dryrun: true, env: { EDITOR: 'cat' } });
    await release.run();
    assert.equal(release.queries.length, 0);
    assert.equal(release.writes.length, 0);
});

for (const branch of ['master', 'releases/5.283.1']) {
    test(`creates a new release from ${branch} at the selected commit`, async () => {
        const release = loadRelease({ branch });
        await release.run();
        assert.equal(release.comparisons[0].head, 'source-sha');
        const checkout = release.commands.findIndex(command => command.includes('checkout --detach source-sha'));
        const commit = release.commands.findIndex(command => command.includes('commit -m'));
        assert.ok(checkout >= 0 && checkout < commit);
        assert.ok(release.commands.some(command => command.includes('checkout -b releases/5.283.2')));
        assert.ok(release.writes.some(write => write.file.endsWith('agentversion') && write.content === '5.283.2\n'));
    });
}

test('compares a master release with the latest release of the major version', async () => {
    const release = loadRelease();
    await release.run();
    assert.equal(release.comparisons[0].base, 'v5.283.0');
});

test('compares a release-branch release with the source release tag', async () => {
    const release = loadRelease({ branch: 'releases/5.282.3', version: '5.282.4' });
    await release.run();
    assert.equal(release.comparisons[0].base, 'v5.282.3');
});

test('falls back to the latest release when the source release tag does not exist', async () => {
    const release = loadRelease({ branch: 'releases/5.282.3', version: '5.282.4', missingTags: ['v5.282.3'] });
    await release.run();
    assert.deepEqual(release.comparisons.map(comparison => comparison.base), ['v5.282.3', 'v5.283.0']);
});

test('skips a newer hotfix release that is not an ancestor of a master release', async () => {
    const release = loadRelease({ version: '5.285.0', releases: ['v5.283.2', 'v5.284.0'], divergedTags: ['v5.283.2'] });
    await release.run();
    assert.equal(release.comparisons.at(-1).base, 'v5.284.0');
});

test('replaces the source release notes instead of prepending to them', async () => {
    const release = loadRelease({
        branch: 'releases/5.283.1',
        releaseNotes: '## Features\n - Old feature (#1)\n\n## Bugs\n\n## Misc\n\n\n## Agent Downloads\n| table |\n'
    });
    await release.run();
    const notes = release.writes.find(write => write.file.endsWith('releaseNote.md')).content;
    assert.doesNotMatch(notes, /Old feature/);
    assert.equal(notes.match(/## Features/g).length, 1);
    assert.match(notes, /\n\n## Agent Downloads\n\| table \|\n$/);
});

test('uses the selected branch for release notes and checkout without a commit override', async () => {
    const release = loadRelease({ branch: 'releases/5.283.1', targetCommitId: '' });
    await release.run();
    assert.equal(release.comparisons[0].head, 'releases/5.283.1');
    assert.ok(release.commands.some(command => command.includes('checkout --detach origin/releases/5.283.1')));
});

for (const branch of ['feature/test', 'releases/5.283', 'releases/v5.283.1', 'releases/5.283.1-preview', 'releases/5.283.1/extra', 'releases/1000.283.1', 'releases/5.283.1\n']) {
    test(`rejects invalid source branch ${branch} before any writes`, async () => {
        const release = loadRelease({ branch });
        await assert.rejects(release.run, /source branch/i);
        assert.equal(release.writes.length, 0);
        assert.equal(release.commands.length, 0);
    });
}

test('rejects reusing the source release version', async () => {
    const release = loadRelease({ branch: 'releases/5.283.2' });
    await assert.rejects(release.run, /differ/i);
    assert.equal(release.writes.length, 0);
    assert.equal(release.commands.length, 0);
});

test('rejects an existing destination branch before changing files', async () => {
    const release = loadRelease({ existingBranch: true });
    await assert.rejects(release.run, /branch.*already exists/i);
    assert.equal(release.writes.length, 0);
});

test('rejects an existing release tag', async () => {
    const release = loadRelease({ releaseError: null });
    await assert.rejects(release.run, /already in use/i);
    assert.equal(release.writes.length, 0);
});

test('does not treat a GitHub outage as an available version', async () => {
    const release = loadRelease({ releaseError: new Error('GitHub unavailable') });
    await assert.rejects(release.run, /GitHub unavailable/);
    assert.equal(release.writes.length, 0);
});

test('does not treat a git remote failure as an available branch', async () => {
    const release = loadRelease({ gitError: new Error('Remote unavailable') });
    await assert.rejects(release.run, /Remote unavailable/);
    assert.equal(release.writes.length, 0);
});

test('can release a source with no changes since the previous tag', async () => {
    const release = loadRelease({ branch: 'releases/5.283.1', commits: [] });
    await release.run();
    assert.equal(release.queries.length, 0);
    assert.ok(release.commands.some(command => command.includes('checkout -b releases/5.283.2')));
});

for (const version of ['5.283', '5.283.2-preview', '5.283.2\n']) {
    test(`rejects invalid target version ${JSON.stringify(version)} before changing files`, async () => {
        const release = loadRelease({ version });
        await assert.rejects(release.run, /Invalid version/);
        assert.equal(release.writes.length, 0);
        assert.equal(release.commands.length, 0);
    });
}
