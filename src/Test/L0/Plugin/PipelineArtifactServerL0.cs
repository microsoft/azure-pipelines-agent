// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Agent.Plugins;
using Agent.Sdk;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.Agent.Util;
using Xunit;
using Pipelines = Microsoft.TeamFoundation.DistributedTask.Pipelines;

namespace Microsoft.VisualStudio.Services.Agent.Tests
{
    public sealed class PipelineArtifactServerL0
    {
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        [InlineData(true)]
        [InlineData(false)]
        public void UploadSourceIsCheckedOnlyWhenBoundaryEnforced(bool enforce)
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string source = CreateSourceWithLinkOutsideMount(root, out string mount);

                using (var hostContext = new TestHostContext(this))
                {
                    var context = CreateContext(hostContext, mount, enforce);

                    if (enforce)
                    {
                        Assert.Throws<InvalidOperationException>(() => PipelineArtifactServer.EnsureSourceWithinMounts(context, source));
                    }
                    else
                    {
                        Assert.Equal(source, PipelineArtifactServer.EnsureSourceWithinMounts(context, source));
                    }
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public void UploadSourceInsideMountIsAllowed()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
                string source = Directory.CreateDirectory(Path.Combine(mount, "out", "sub")).FullName;
                File.WriteAllText(Path.Combine(source, "file.txt"), "content");

                using (var hostContext = new TestHostContext(this))
                {
                    var context = CreateContext(hostContext, mount, enforce: true);

                    // The guard returns the link-resolved path, e.g. /private/var for /var on macOS.
                    Assert.Equal(PluginFileAccessGuard.ResolveAllLinks(source), PipelineArtifactServer.EnsureSourceWithinMounts(context, source));
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        // The check must run before any server call, so a blocked source fails without a connection.
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Plugin")]
        public async Task UploadAsyncRejectsSourceLinkingOutsideMountBeforeContactingServer()
        {
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                string source = CreateSourceWithLinkOutsideMount(root, out string mount);

                using (var hostContext = new TestHostContext(this))
                {
                    var context = CreateContext(hostContext, mount, enforce: true);
                    var server = new PipelineArtifactServer(null);

                    await Assert.ThrowsAsync<InvalidOperationException>(() => server.UploadAsync(
                        context,
                        Guid.NewGuid(),
                        1,
                        "drop",
                        source,
                        properties: null,
                        CancellationToken.None));
                }
            }
            finally
            {
                IOUtil.DeleteDirectory(root, CancellationToken.None);
            }
        }

        private static string CreateSourceWithLinkOutsideMount(string root, out string mount)
        {
            mount = Directory.CreateDirectory(Path.Combine(root, "mount")).FullName;
            string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
            string source = Directory.CreateDirectory(Path.Combine(mount, "out")).FullName;
            Util.PluginFileAccessGuardL0.CreateDirectoryLink(Path.Combine(source, "link"), outside);
            return source;
        }

        private static AgentTaskPluginExecutionContext CreateContext(TestHostContext hostContext, string mount, bool enforce)
        {
            var context = new AgentTaskPluginExecutionContext(hostContext.GetTrace());
            context.Variables["DistributedTask.Agent.EnforceContainerBoundary"] = new VariableValue(enforce ? "true" : "false");
            context.Container = new ContainerInfo(new Pipelines.ContainerResource() { Alias = "container", Image = "foo" }, isJobContainer: false);
            context.Container.MountVolumes.Add(new MountVolume(mount, "/mount"));
            return context;
        }
    }
}
