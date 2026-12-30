const cp = require('child_process');
const fs = require('fs');
const path = require('path');
const tl = require('azure-pipelines-task-lib/task');
const util = require('./util');

const { Octokit } = require("@octokit/rest");
const { graphql } = require("@octokit/graphql");
const fetch = require('node-fetch');

const OWNER = 'microsoft';
const REPO = 'azure-pipelines-agent';
const GIT = 'git';
const VALID_RELEASE_RE = /^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?![\s\S])/;
const octokit = new Octokit({}); // only read-only operations, no need to auth

const graphqlWithFetch = graphql.defaults({ // Create a reusable GraphQL instance with fetch
    request: {
        fetch,
    },
    headers: {
        authorization: process.env.GITHUB_TOKEN ? `bearer ${process.env.GITHUB_TOKEN}` : undefined,
    }
});

process.env.EDITOR = process.env.EDITOR === undefined ? 'code --wait' : process.env.EDITOR;

var opt = require('node-getopt').create([
    ['', 'dryrun', 'Dry run only, do not actually commit new release'],
    ['', 'derivedFrom=version', 'Used to get PRs merged since this release was created', 'lastMinorRelease'],
    ['', 'branch=branch', 'Source branch: master or releases/<major>.<minor>.<patch>', 'master'],
    ['', 'targetCommitId=commit', 'Source commit for the release branch and release notes', ''],
    ['h', 'help', 'Display this help'],
])
    .setHelp(
        'Usage: node createReleaseBranch.js [OPTION] <version>\n' +
        '\n' +
        '[[OPTIONS]]\n'
    )
    .bindHelp()     // bind option 'help' to default action
    .parseSystem(); // parse command line

async function verifyNewReleaseTagOk(newRelease) {
    if (!newRelease || !newRelease.match(VALID_RELEASE_RE) || newRelease.endsWith('.999.999')) {
        throw new Error(`Invalid version '${newRelease}'. Version must be in the form of <major>.<minor>.<patch> where each level is 0-999`);
    }
    try {
        var tag = 'v' + newRelease;
        await octokit.repos.getReleaseByTag({
            owner: OWNER,
            repo: REPO,
            tag: tag
        });
    }
    catch (error) {
        if (error.status !== 404) {
            throw error;
        }
        console.log(`Version ${newRelease} is available for use`);
        return;
    }
    throw new Error(`Version ${newRelease} is already in use`);
}

function writeAgentVersionFile(newRelease) {
    console.log('Writing agent version file')
    if (!opt.options.dryrun) {
        fs.writeFileSync(path.join(__dirname, '..', 'src', 'agentversion'), `${newRelease}\n`);
    }
    return newRelease;
}

async function fetchPRsForSHAsGraphQL(commitSHAs) {
    if (commitSHAs.length === 0) {
        return [];
    }
    if (!process.env.GITHUB_TOKEN) {
        // GitHub's GraphQL API always requires authentication; only dry runs reach here without a token.
        console.log('No GitHub token in this dry run; skipping the merged PR lookup.');
        return [];
    }

    var queryParts = commitSHAs.map((sha, index) => `
    commit${index + 1}: object(expression: "${sha}") { ... on Commit { associatedPullRequests(first: 1) { 
    edges { node { title number createdAt closedAt labels(first: 10) { edges { node { name } } } } } } } }`);

    var fullQuery = `
        query ($repo: String!, $owner: String!) {
          repository(name: $repo, owner: $owner) {
            ${queryParts.join('\n')}
          }
        }
    `;

    try {
        var response = await graphqlWithFetch(fullQuery, {
            repo: REPO,
            owner: OWNER,
        });

        var prs = [];
        Object.keys(response.repository).forEach(commitKey => {
            var commit = response.repository[commitKey];
            if (commit && commit.associatedPullRequests) {
                commit.associatedPullRequests.edges.forEach(pr => {
                    prs.push({
                        title: pr.node.title,
                        number: pr.node.number,
                        createdAt: pr.node.createdAt,
                        closedAt: pr.node.closedAt,
                        labels: pr.node.labels.edges.map(label => ({ name: label.node.name })), // Extract label names
                    });
                });
            }
        });
        return prs;
    } catch (e) {
        console.log(e);
        console.error(`Error fetching PRs via GraphQL.`);
        process.exit(-1);
    }
}

async function fetchPRsSincePreviousReleaseAndEditReleaseNotes(newRelease, callback) {
    try {
        var latestReleases = await octokit.repos.listReleases({
            owner: OWNER,
            repo: REPO
        })

        var filteredReleases = latestReleases.data.filter(release => !release.draft); // consider only pre-releases and published releases

        var majorVersion = parseInt(newRelease.split('.')[0]);
        var releaseTagPrefix = 'v' + majorVersion;
        console.log(`Getting latest release starting with ${releaseTagPrefix}`);

        var startsWith = prefix => release => release.tag_name.toLowerCase().startsWith(prefix.toLowerCase());
        var candidateReleases = filteredReleases.filter(startsWith(releaseTagPrefix));

        // Fall back to previous major version if no releases found for current major version
        if (candidateReleases.length === 0 && majorVersion > 0) {
            var fallbackPrefix = 'v' + (majorVersion - 1);
            console.log(`No releases found with prefix ${releaseTagPrefix}, falling back to ${fallbackPrefix}`);
            candidateReleases = filteredReleases.filter(startsWith(fallbackPrefix));
        }

        if (candidateReleases.length === 0) {
            console.log(`Error: No releases found with prefix ${releaseTagPrefix} or fallback. Aborting.`);
            process.exit(-1);
        }

        var head = opt.options.targetCommitId || opt.options.branch;
        var candidateTags = candidateReleases.map(release => release.tag_name);
        var sourceRelease = opt.options.branch.match(/^releases\/(.+)$/);
        if (sourceRelease) {
            candidateTags.unshift(`v${sourceRelease[1]}`);
        }

        var comparison;
        try {
            // Use the newest release that is an ancestor of the source, skipping releases cut on other release branches.
            for (var tag of candidateTags) {
                try {
                    var candidate = await octokit.repos.compareCommits({ owner: OWNER, repo: REPO, base: tag, head: head });
                    if (candidate.data.status === 'ahead' || candidate.data.status === 'identical') {
                        console.log(`Previous release tag is ${tag}`);
                        comparison = candidate;
                        break;
                    }
                    console.log(`Skipping ${tag}: it is not an ancestor of ${head}`);
                } catch (e) {
                    if (e.status !== 404) {
                        throw e;
                    }
                    console.log(`Skipping ${tag}: tag not found`);
                }
            }
            if (!comparison) {
                throw new Error(`None of the releases ${candidateTags.join(', ')} is an ancestor of ${head}.`);
            }

            var commitSHAs = comparison.data.commits.map(commit => commit.sha);
            try {
                var allPRs = await fetchPRsForSHAsGraphQL(commitSHAs);
                editReleaseNotesFile({ items: allPRs });
            } catch (e) {
                console.log(e);
                console.log(`Error: Problem in fetching PRs using commit SHA. Aborting.`);
                process.exit(-1);
            }

        } catch (e) {
            console.log(e);
            console.log(`Error: Cannot find commits changes. Aborting.`);
            process.exit(-1);
        }
    }
    catch (e) {
        console.log(e);
        console.log(`Error: Cannot find releases. Aborting.`);
        process.exit(-1);
    }
}


async function fetchPRsSinceLastReleaseAndEditReleaseNotes(newRelease, callback) {
    var derivedFrom = opt.options.derivedFrom;
    console.log("Derived from %o", derivedFrom);

    try {
        var releaseInfo;

        // If derivedFrom is 'lastMinorRelease', fetch PRs by comparing with the previous release.
        // For example:
        // - If newRelease = 4.255.0, it will compare changes with the latest RELEASE/PRE-RELEASE tag starting with 4.xxx.xxx.
        // - If newRelease = 3.255.1, it will compare changes with the latest RELEASE/PRE-RELEASE tag starting with 3.xxx.xxx.
        if (derivedFrom === 'lastMinorRelease') {
            console.log("Fetching PRs by comparing with the previous release.")
            await fetchPRsSincePreviousReleaseAndEditReleaseNotes(newRelease, callback);
            return;
        }
        else if (derivedFrom !== 'latest') {
            var tag = 'v' + derivedFrom;

            console.log(`Getting release by tag ${tag}`);

            releaseInfo = await octokit.repos.getReleaseByTag({
                owner: OWNER,
                repo: REPO,
                tag: tag
            });
        }
        else {
            console.log("Getting latest release");

            releaseInfo = await octokit.repos.getLatestRelease({
                owner: OWNER,
                repo: REPO
            });
        }

        var branch = opt.options.branch;
        var lastReleaseDate = releaseInfo.data.published_at;
        console.log(`Fetching PRs merged since ${lastReleaseDate} on ${branch}`);
        try {
            var results = await octokit.search.issuesAndPullRequests({
                q: `type:pr+is:merged+repo:${OWNER}/${REPO}+base:${branch}+merged:>=${lastReleaseDate}`,
                order: 'asc',
                sort: 'created'
            })
            editReleaseNotesFile(results.data);
        }
        catch (e) {
            console.log(`Error: Problem fetching PRs: ${e}`);
            process.exit(-1);
        }
    }
    catch (e) {
        console.log(e);
        console.log(`Error: Cannot find release ${opt.options.derivedFrom}. Aborting.`);
        process.exit(-1);
    }
}


function editReleaseNotesFile(body) {
    var releaseNotesFile = path.join(__dirname, '..', 'releaseNote.md');
    var existingReleaseNotes = fs.readFileSync(releaseNotesFile).toString();
    // A release branch's notes start with that release's PR sections; keep only the downloads template.
    var templateStart = existingReleaseNotes.indexOf('## Agent Downloads');
    if (templateStart > 0) {
        existingReleaseNotes = existingReleaseNotes.substring(templateStart);
    }
    var newPRs = { 'Features': [], 'Bugs': [], 'Misc': [] };
    body.items.forEach(function (item) {
        var category = 'Misc';
        item.labels.forEach(function (label) {
            if (category) {
                if (label.name === 'bug') {
                    category = 'Bugs';
                }
                if (label.name === 'enhancement') {
                    category = 'Features';
                }
                if (label.name === 'internal') {
                    category = null;
                }
            }
        });
        if (category) {
            newPRs[category].push(` - ${item.title} (#${item.number})`);
        }
    });
    var newReleaseNotes = '';
    var categories = ['Features', 'Bugs', 'Misc'];
    categories.forEach(function (category) {
        newReleaseNotes += `## ${category}\n${newPRs[category].join('\n')}\n\n`;
    });

    newReleaseNotes += existingReleaseNotes;
    var editorCmd = `${process.env.EDITOR} ${releaseNotesFile}`;
    console.log(editorCmd);
    if (opt.options.dryrun) {
        console.log('Found the following PRs = %o', newPRs);
        console.log('\n\n');
        console.log(newReleaseNotes);
        console.log('\n');
    }
    else {
        fs.writeFileSync(releaseNotesFile, newReleaseNotes);
        try {
            cp.execSync(`${process.env.EDITOR} ${releaseNotesFile}`, {
                stdio: [process.stdin, process.stdout, process.stderr]
            });
        }
        catch (err) {
            console.log(err.message);
            process.exit(-1);
        }
    }
}

function commitAndPush(directory, release, branch) {
    util.execInForeground(GIT + " checkout -b " + branch, directory, opt.options.dryrun);
    util.execInForeground(`${GIT} commit -m "Agent Release ${release}" `, directory, opt.options.dryrun);
    util.execInForeground(`${GIT} -c credential.helper='!f() { echo "username=x-access-token"; echo "password=$GITHUB_TOKEN"; };f' push --set-upstream origin ${branch}`, directory, opt.options.dryrun);
}

function commitAgentChanges(directory, release) {
    var newBranch = `releases/${release}`;
    util.execInForeground(`${GIT} add ${path.join('src', 'agentversion')}`, directory, opt.options.dryrun);
    util.execInForeground(`${GIT} add releaseNote.md`, directory, opt.options.dryrun);
    util.execInForeground(`${GIT} config --global user.email "azure-pipelines-bot@microsoft.com"`, null, opt.options.dryrun);
    util.execInForeground(`${GIT} config --global user.name "azure-pipelines-bot"`, null, opt.options.dryrun);
    commitAndPush(directory, release, newBranch);
}

function checkGitStatus() {
    var git_status = cp.execSync(`${GIT} status --untracked-files=no --porcelain`, { encoding: 'utf-8' });
    if (git_status) {
        console.log('You have uncommited changes in this clone. Aborting.');
        console.log(git_status);
        if (!opt.options.dryrun) {
            process.exit(-1);
        }
    }
    else {
        console.log('Git repo is clean.');
    }
    return git_status;
}

async function main() {
    try {
        var newRelease = opt.argv[0];
        if (newRelease === undefined) {
            console.log('Error: You must supply a version');
            process.exit(-1);
        }
        const sourceBranch = opt.options.branch;
        if (!/^(?:master|releases\/[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3})(?![\s\S])/.test(sourceBranch)) {
            throw new Error('The source branch must be master or releases/<major>.<minor>.<patch> (each component 0-999).');
        }
        if (sourceBranch === `releases/${newRelease}`) {
            throw new Error('The requested version must differ from the source release branch version.');
        }
        if (!opt.options.dryrun && !process.env.GITHUB_TOKEN) {
            throw new Error('GITHUB_TOKEN is required to look up merged PRs and push the release branch.');
        }
        util.verifyMinimumNodeVersion();
        util.verifyMinimumGitVersion();
        await verifyNewReleaseTagOk(newRelease);
        const existingBranch = cp.execSync(`${GIT} ls-remote --heads origin refs/heads/releases/${newRelease}`, { encoding: 'utf-8' });
        if (existingBranch.trim()) {
            throw new Error(`Release branch releases/${newRelease} already exists.`);
        }
        checkGitStatus();
        util.execInForeground(`${GIT} checkout --detach ${opt.options.targetCommitId || `origin/${sourceBranch}`}`, path.join(__dirname, '..'), opt.options.dryrun);
        writeAgentVersionFile(newRelease);
        await fetchPRsSinceLastReleaseAndEditReleaseNotes(newRelease);
        commitAgentChanges(path.join(__dirname, '..'), newRelease);
        console.log('done.');
    }
    catch (err) {
        tl.setResult(tl.TaskResult.Failed, err.message || 'run() failed', true);
        throw err;
    }
}

if (require.main === module) {
    main();
}

module.exports = { main };