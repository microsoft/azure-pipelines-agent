// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.VisualStudio.Services.Agent.Listener.Configuration;
using System;
using System.IO;
using System.Security.Cryptography;
using Xunit;

namespace Microsoft.VisualStudio.Services.Agent.Tests.Listener.Configuration
{
    public sealed class RSAFileKeyManagerL0 : IDisposable
    {
        private readonly string _root;

        public RSAFileKeyManagerL0()
        {
            // The folder name has a space on purpose.
            _root = Path.Combine(Path.GetTempPath(), $"agent key {Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Common")]
        [Trait("SkipOn", "windows")]
        public void CreateKey_CreatesKeyFileReadableOnlyByOwner()
        {
            using (var hc = new TestHostContext(this))
            {
                var keyManager = CreateKeyManager(hc);

                keyManager.CreateKey(false, false).Dispose();

                string keyFile = hc.GetConfigFile(WellKnownConfigFile.RSACredentials);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Common")]
        public void CreateKey_SavedKeyCanBeLoadedAgain()
        {
            using (var hc = new TestHostContext(this))
            {
                var keyManager = CreateKeyManager(hc);

                using (RSA created = keyManager.CreateKey(false, false))
                using (RSA loaded = keyManager.GetKey())
                {
                    RSAParameters expected = created.ExportParameters(true);
                    RSAParameters actual = loaded.ExportParameters(true);
                    Assert.Equal(expected.Modulus, actual.Modulus);
                    Assert.Equal(expected.D, actual.D);
                }
            }
        }

        private RSAFileKeyManager CreateKeyManager(TestHostContext hc)
        {
            hc.RootDirectoryOverride = _root;
            var keyManager = new RSAFileKeyManager();
            ((IAgentService)keyManager).Initialize(hc);
            return keyManager;
        }
    }
}
