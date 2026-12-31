// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Agent.Sdk.SecretMasking;
using Microsoft.Security.Utilities;
using Microsoft.VisualStudio.Services.Agent.Worker;
using Moq;
using Xunit;

namespace Microsoft.VisualStudio.Services.Agent.Tests.Worker
{
    public sealed class TaskDecoratorManagerL0
    {
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void IsInjectedTaskForTarget_TaskWithTargetPrefix()
        {
            var executionContext = new Mock<IExecutionContext>();

            const String PostTargetTask = "__system_posttargettask_";
            const String PreTargetTask = "__system_pretargettask_";
            var taskWithPreTarget = $"{PreTargetTask}TestTask";
            var taskWithPostTarget = $"{PostTargetTask}TestTask";

            TaskDecoratorManager decoratorManager = new TaskDecoratorManager();

            Assert.True(decoratorManager.IsInjectedTaskForTarget(taskWithPostTarget, executionContext.Object));
            Assert.True(decoratorManager.IsInjectedTaskForTarget(taskWithPreTarget, executionContext.Object));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void IsInjectedTaskForTarget_TaskWithoutTargetPrefix()
        {
            var executionContext = new Mock<IExecutionContext>();

            var taskWithoutTarget = "TestTask";

            TaskDecoratorManager decoratorManager = new TaskDecoratorManager();

            Assert.False(decoratorManager.IsInjectedTaskForTarget(taskWithoutTarget, executionContext.Object));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void IsInjectedTaskForTarget_NullValueInTaskName()
        {
            var executionContext = new Mock<IExecutionContext>();

            TaskDecoratorManager decoratorManager = new TaskDecoratorManager();

            Assert.False(decoratorManager.IsInjectedTaskForTarget(null, executionContext.Object));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void IsInjectedInputsContainsSecrets_MaskingFails_ThrowsInsteadOfReportingSecret()
        {
            using var testHostContext = new TestHostContext(this);
            using var ossMasker = new OssSecretMasker(new[] { new ThrowingPattern() });
            using var masker = LoggedSecretMasker.Create(ossMasker);
            var hostContext = new Mock<IHostContext>();
            hostContext.Setup(x => x.GetTrace(It.IsAny<string>())).Returns(testHostContext.GetTrace());
            hostContext.Setup(x => x.SecretMasker).Returns(masker);

            var decoratorManager = new TaskDecoratorManager();
            decoratorManager.Initialize(hostContext.Object);

            // A literal '**#**' input is unchanged by masking, so it is not a failure.
            Assert.False(decoratorManager.IsInjectedInputsContainsSecrets(
                new Dictionary<string, string> { { "target_plain", OssSecretMasker.FailedMaskingRedaction } },
                out _));

            var ex = Assert.Throws<InvalidOperationException>(() => decoratorManager.IsInjectedInputsContainsSecrets(
                new Dictionary<string, string> { { "target_input", "value BOOM1" } },
                out _));
            Assert.DoesNotContain("BOOM1", ex.Message);
        }

        private sealed class ThrowingPattern : RegexPattern
        {
            public ThrowingPattern()
                : base(id: "TEST001/001", name: "ThrowingPattern", label: "a test", DetectionMetadata.None, pattern: "BOOM[0-9]+")
            {
            }

            public override Tuple<string, string> GetMatchIdAndName(string match)
            {
                throw new InvalidOperationException("Simulated masker failure");
            }
        }
    }
}
