// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Microsoft.TeamFoundation.DistributedTask.WebApi;

namespace Microsoft.VisualStudio.Services.Agent.Listener;

// Extends only the create-session request while the agent uses an SDK without RequestId.
[DataContract]
internal sealed class CloudTaskAgentSession : TaskAgentSession
{
    public CloudTaskAgentSession(string ownerName, TaskAgentReference agent, IDictionary<string, string> systemCapabilities, Guid requestId)
        : base(ownerName, agent, systemCapabilities)
    {
        RequestId = requestId;
    }

    [DataMember]
    public Guid RequestId { get; }
}
