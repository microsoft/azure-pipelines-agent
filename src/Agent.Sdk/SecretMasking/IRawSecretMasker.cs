// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System;

namespace Agent.Sdk.SecretMasking
{
    /// <summary>
    /// Rerpresents a raw secret masker without the features that <see
    /// cref="ILoggedSecretMasker"/> adds.
    /// </summary>
    public interface IRawSecretMasker : IDisposable
    {
        int MinSecretLength { get; set; }

        void AddRegex(string pattern);

        /// <summary>
        /// Adds a regex along with where it came from. Implementations may use
        /// the origin for diagnostics; by default it is ignored.
        /// </summary>
        void AddRegex(string pattern, string origin) => AddRegex(pattern);
        void AddValue(string value);
        void AddValueEncoder(Func<string, string> encoder);
        string MaskSecrets(string input);
        void RemoveShortSecretsFromDictionary();
    }
}
