// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Xunit;
using System.Collections.Generic;
using Moq;
using Microsoft.VisualStudio.Services.Agent.Worker;
using Microsoft.VisualStudio.Services.Agent.Worker.Handlers;

namespace Test.L0.Worker.Handlers
{
    public sealed class ProcessHandlerHelperL0
    {
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void EmptyLineTest()
        {
            string argsLine = "";
            string expectedArgs = "";

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(argsLine, new());

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void BasicTest()
        {
            string argsLine = "%VAR1% 2";
            string expectedArgs = "value1 2";
            var testEnv = new Dictionary<string, string>()
            {
                ["VAR1"] = "value1"
            };
            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(argsLine, testEnv);

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void TestWithMultipleVars()
        {
            string argsLine = "1 %VAR1% %VAR2%";
            string expectedArgs = "1 value1 value2";
            var testEnv = new Dictionary<string, string>()
            {
                ["VAR1"] = "value1",
                ["VAR2"] = "value2"
            };

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(argsLine, testEnv);

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Theory]
        [InlineData("%VAR1% %VAR2%%VAR3%", "1 23")]
        [InlineData("%VAR1% %VAR2%_%VAR3%", "1 2_3")]
        [InlineData("%VAR1%%VAR2%%VAR3%", "123")]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void TestWithCloseVars(string inputArgs, string expectedArgs)
        {
            var testEnv = new Dictionary<string, string>()
            {
                { "VAR1", "1" },
                { "VAR2", "2" },
                { "VAR3", "3" }
            };

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(inputArgs, testEnv);

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void NestedVariablesNotExpands()
        {
            string argsLine = "%VAR1% %VAR2%";
            string expectedArgs = "%NESTED% 2";
            var testEnv = new Dictionary<string, string>()
            {
                { "VAR1", "%NESTED%" },
                { "VAR2", "2"},
                { "NESTED", "nested" }
            };

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(argsLine, testEnv);

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void SkipsInvalidEnv()
        {
            string argsLine = "%VAR1% 2";
            var testEnv = new Dictionary<string, string>()
            {
                { "VAR1", null}
            };

            string expectedArgs = "%VAR1% 2";

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(argsLine, testEnv);

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        [InlineData("%var")]
        [InlineData("%someothervar%")]
        public void TestNoChanges(string input)
        {
            var testEnv = new Dictionary<string, string>
            {
                { "var", "value" }
            };
            var (output, _) = ProcessHandlerHelper.ExpandCmdEnv(input, testEnv);

            Assert.Equal(input, output);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void EnvVarSubstitutionNotExpanded_ByDefault()
        {
            var testEnv = new Dictionary<string, string> { { "V", "HelloWorld" } };

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv("%V:~0%", testEnv);

            Assert.Equal("%V:~0%", actualArgs);
        }

        [Theory]
        [InlineData("%V:~0%", "HelloWorld")]
        [InlineData("%V:~0,3%", "Hel")]
        [InlineData("%V:~-3%", "rld")]
        [InlineData("%V:~5,-2%", "Wor")]
        [InlineData("%V:~%", "HelloWorld")]
        [InlineData("%V:~,3%", "Hel")]
        [InlineData("%V:~2,%", "")]
        [InlineData("%V:~ 2%", "lloWorld")]
        [InlineData("%V:~+2%", "lloWorld")]
        [InlineData("%V:~0x2%", "lloWorld")]
        [InlineData("%V:~07%", "rld")]
        [InlineData("%V:~1,2147483647%", "elloWorld")]
        [InlineData("%V:~1,99999999999%", "elloWorld")]
        [InlineData("%V:L=x%", "HexxoWorxd")]
        [InlineData("%V:*l=X%", "XloWorld")]
        [InlineData("%V:o%W=Q%", "HelloWorld")]
        [InlineData("%V:~09%", "%V:~09%")]
        [InlineData("%V:~2 %", "%V:~2 %")]
        [InlineData("%V:~+%", "%V:~+%")]
        [InlineData("%V:~l=X%", "%V:~l=X%")]
        [InlineData("%V:=X%", "%V:=X%")]
        [InlineData("%MISSING:~0%", "%MISSING:~0%")]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void EnvVarSubstitutionExpandedLikeCmd(string inputArgs, string expectedArgs)
        {
            var testEnv = new Dictionary<string, string> { { "V", "HelloWorld" } };

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(inputArgs, testEnv, expandEnvVarSubstitution: true);

            Assert.Equal(expectedArgs, actualArgs);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        [Trait("Category", "Worker")]
        [Trait("SkipOn", "darwin")]
        [Trait("SkipOn", "linux")]
        public void WindowsCaseInsensetiveTest()
        {
            string argsLine = "%var1% 2";
            var testEnv = new Dictionary<string, string>()
            {
                { "VAR1", "value1"}
            };

            string expandedArgs = "value1 2";

            var (actualArgs, _) = ProcessHandlerHelper.ExpandCmdEnv(argsLine, testEnv);
            Assert.Equal(expandedArgs, actualArgs);
        }

        [Theory]
        [InlineData("%var%", "1 & echo 23")]
        [InlineData("%var%%", "1 & echo 23")]
        [InlineData("%%var%", "1 & echo 23")]
        [InlineData("1 & echo 23", "")]
        [InlineData("1 ; whoami", "")]
        [InlineData("1 | whoami", "")]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void ArgsValidation_Failes(string inputArgs, string envVarValue)
        {
            var testEnv = new Dictionary<string, string>
            {
                {"var", envVarValue},
            };

            var mockContext = CreateMockExecContext();

            var (isValid, _) = ProcessHandlerHelper.ValidateInputArgumentsV2(mockContext.Object, inputArgs, testEnv, false);

            Assert.False(isValid);
        }

        [Theory]
        [InlineData("", "")]
        [InlineData("%", "")]
        [InlineData("1 2", "")]
        [InlineData("1 %var%", "2")]
        [InlineData("1 \"2\"", "")]
        [InlineData("%%var%%", "1")]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void ArgsValidation_Passes(string inputArgs, string envVarValue)
        {
            var testEnv = new Dictionary<string, string>
            {
                {"var", envVarValue},
            };

            var mockContext = CreateMockExecContext();

            var (isValid, _) = ProcessHandlerHelper.ValidateInputArgumentsV2(mockContext.Object, inputArgs, testEnv, false);

            Assert.True(isValid);
        }

        [Theory]
        [InlineData("%var:~0%", false, true)]
        [InlineData("%var:~0%", true, false)]
        [InlineData("%var:1=2%", true, false)]
        [InlineData("%var:~-1,1%", true, true)]
        [InlineData("%sha:~0,8%", true, true)]
        [InlineData("%DATE:~-4%", true, true)]
        [InlineData("%DATE%sha%var%", false, true)]
        [InlineData("%DATE%sha%var%", true, false)]
        [InlineData("%DATE:~-4%sha%var%", true, false)]
        [InlineData("%PROMPT%sha%var%", false, true)]
        [InlineData("%PROMPT%sha%var%", true, false)]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void ArgsValidation_EnvVarSubstitution(string inputArgs, bool validateEnvVarSubstitution, bool expectedIsValid)
        {
            var testEnv = new Dictionary<string, string>
            {
                { "var", "1 & echo 23" },
                { "sha", "abc1234567890def" }
            };
            var mockContext = CreateMockExecContext(validateEnvVarSubstitution);

            var (isValid, telemetry) = ProcessHandlerHelper.ValidateInputArgumentsV2(mockContext.Object, inputArgs, testEnv, false);

            Assert.Equal(expectedIsValid, isValid);
            if (validateEnvVarSubstitution)
            {
                Assert.Equal(!expectedIsValid, (bool)telemetry["blockedByEnvVarSubstitution"]);
            }
            else
            {
                Assert.Null(telemetry);
            }
        }

        [Theory]
        [InlineData("%var:~(=Q%")]
        [InlineData("%var:*b=(%")]
        [InlineData("%var:~09%x%")]
        [InlineData("%var:(=% %CMDCMDLINE%")]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void ArgsValidation_EnvVarSubstitution_KeepsExistingBlocks(string inputArgs)
        {
            var testEnv = new Dictionary<string, string>
            {
                { "var", "abc" },
                { "x", "1 & echo 23" }
            };
            var mockContext = CreateMockExecContext(validateEnvVarSubstitution: true);

            var (isValid, _) = ProcessHandlerHelper.ValidateInputArgumentsV2(mockContext.Object, inputArgs, testEnv, false);

            Assert.False(isValid);
        }

        [Theory]
        [InlineData(@"C:\agent\_work\1\s", false)]
        [InlineData(@"c:\agent", false)]
        [InlineData(@"D:\a\1\s", true)]
        [InlineData(null, true)]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void ArgsValidation_EnvVarSubstitution_CmdDriveVariable(string workingDirectory, bool expectedIsValid)
        {
            var testEnv = new Dictionary<string, string>
            {
                { "var", "1 & echo 23" },
                { "sha", "abc1234567890def" }
            };
            var mockContext = CreateMockExecContext(validateEnvVarSubstitution: true);

            var (isValid, _) = ProcessHandlerHelper.ValidateInputArgumentsV2(mockContext.Object, "%=C:%sha%var%", testEnv, false, workingDirectory);

            Assert.Equal(expectedIsValid, isValid);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker.Handlers")]
        public void ArgsValidationV1_EnvVarSubstitution_Fails()
        {
            var testEnv = new Dictionary<string, string> { { "var", "1 & echo 23" } };
            var mockContext = CreateMockExecContext(validateEnvVarSubstitution: true);

            var (isValid, telemetry) = ProcessHandlerHelper.ValidateInputArguments("%var:~0%", testEnv, mockContext.Object);

            Assert.False(isValid);
            Assert.True((bool)telemetry["blockedByEnvVarSubstitution"]);
        }

        private Mock<IExecutionContext> CreateMockExecContext()
        {
            var mockContext = new Mock<IExecutionContext>();
            mockContext.Setup(x => x.GetVariableValueOrDefault(It.IsAny<string>())).Returns("true");

            return mockContext;
        }

        private Mock<IExecutionContext> CreateMockExecContext(bool validateEnvVarSubstitution)
        {
            var mockContext = CreateMockExecContext();
            mockContext
                .Setup(x => x.GetVariableValueOrDefault("DistributedTask.Agent.ValidateCmdEnvVarSubstitution"))
                .Returns(validateEnvVarSubstitution ? "true" : "false");

            return mockContext;
        }
    }
}
