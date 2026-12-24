// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Agent.Sdk;
using Microsoft.VisualStudio.Services.Agent.Util;

namespace Microsoft.VisualStudio.Services.Agent.Listener.Configuration
{
    public class RSAFileKeyManager : AgentService, IRSAKeyManager
    {
        private string _keyFile;

        public RSA CreateKey(bool enableAgentKeyStoreInNamedContainer, bool useCng)
        {
            RSACryptoServiceProvider rsa = null;
            if (!File.Exists(_keyFile))
            {
                Trace.Info("Creating new RSA key using 2048-bit key length");

                rsa = new RSACryptoServiceProvider(2048);

                // Now write the parameters to disk
                SaveKeyFile(new RSAParametersSerializable("", false, rsa.ExportParameters(true)));
                Trace.Info(StringUtil.Format("Successfully saved RSA key parameters to file {0}", _keyFile));
            }
            else
            {
                Trace.Info(StringUtil.Format("Found existing RSA key parameters file {0}", _keyFile));

                rsa = new RSACryptoServiceProvider();
                rsa.ImportParameters(IOUtil.LoadObject<RSAParametersSerializable>(_keyFile).RSAParameters);
            }

            return rsa;
        }

        public void DeleteKey()
        {
            if (File.Exists(_keyFile))
            {
                Trace.Info(StringUtil.Format("Deleting RSA key parameters file {0}", _keyFile));
                File.Delete(_keyFile);
            }
        }

        public RSA GetKey()
        {
            if (!File.Exists(_keyFile))
            {
                throw new CryptographicException(StringUtil.Loc("RSAKeyFileNotFound", _keyFile));
            }

            Trace.Info(StringUtil.Format("Loading RSA key parameters from file {0}", _keyFile));

            var parameters = IOUtil.LoadObject<RSAParametersSerializable>(_keyFile).RSAParameters;
            var rsa = new RSACryptoServiceProvider();
            rsa.ImportParameters(parameters);
            return rsa;
        }

        void IAgentService.Initialize(IHostContext context)
        {
            base.Initialize(context);

            _keyFile = context.GetConfigFile(WellKnownConfigFile.RSACredentials);
        }

        // The file is created with owner-only permissions from the start, rather than changed afterwards.
        private void SaveKeyFile(RSAParametersSerializable parameters)
        {
            const UnixFileMode ownerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!PlatformUtil.RunningOnWindows)
            {
                options.UnixCreateMode = ownerReadWrite;
            }

            using (var stream = new FileStream(_keyFile, options))
            {
                if (!PlatformUtil.RunningOnWindows)
                {
                    // The create mode is reduced by the umask, so set the exact mode on the open file.
                    try
                    {
                        File.SetUnixFileMode(stream.SafeFileHandle, ownerReadWrite);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        Trace.Warning(StringUtil.Format("Unable to set permissions for RSA key parameters file {0}: {1}", _keyFile, ex.Message));
                    }
                }

                using (var writer = new StreamWriter(stream, Encoding.UTF8))
                {
                    writer.Write(StringUtil.ConvertToJson(parameters));
                }
            }
        }
    }
}
