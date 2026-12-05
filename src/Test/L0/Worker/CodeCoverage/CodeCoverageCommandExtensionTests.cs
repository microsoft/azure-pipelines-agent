// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.TeamFoundation.TestManagement.WebApi;
using Microsoft.VisualStudio.Services.Agent.Worker;
using Microsoft.VisualStudio.Services.Agent.Worker.CodeCoverage;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Xunit;

namespace Microsoft.VisualStudio.Services.Agent.Tests.Worker.CodeCoverage
{
    public class CodeCoverageCommandExtensionTests
    {
        private Mock<IExecutionContext> _ec;
        private List<string> _warnings = new List<string>();
        private List<string> _errors = new List<string>();
        private Mock<ICodeCoverageSummaryReader> _mocksummaryReader;
        private Mock<IExtensionManager> _mockExtensionManager;
        private Mock<ICodeCoveragePublisher> _mockCodeCoveragePublisher;
        private Mock<IAsyncCommandContext> _mockCommandContext;
        private List<CodeCoverageStatistics> _codeCoverageStatistics;
        private Variables _variables;

        #region publish code coverage tests
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCodeCoverageWithNoCCTool()
        {
            using (var _hc = SetupMocks())
            {
                var publishCCCommand = new CodeCoverageCommandExtension();
                publishCCCommand.Initialize(_hc);
                var command = new Command("codecoverage", "publish");
                command.Properties.Add("summaryfile", "a.xml");
                Assert.Throws<ArgumentException>(() => publishCCCommand.ProcessCommand(_ec.Object, command));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCodeCoverageWithRelease()
        {
            using (var _hc = SetupMocks())
            {
                var publishCCCommand = new CodeCoverageCommandExtension();
                publishCCCommand.Initialize(_hc);
                var command = new Command("codecoverage", "publish");
                _variables.Set("system.hostType", "release");
                publishCCCommand.ProcessCommand(_ec.Object, command);
                Assert.Equal(1, _warnings.Count);
                Assert.Equal(0, _errors.Count);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCodeCoverageWithNoSummaryFileInput()
        {
            using (var _hc = SetupMocks())
            {
                var publishCCCommand = new CodeCoverageCommandExtension();
                publishCCCommand.Initialize(_hc);
                var command = new Command("codecoverage", "publish");
                Assert.Throws<ArgumentException>(() => publishCCCommand.ProcessCommand(_ec.Object, command));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCodeCoverageWithInvalidCCTool()
        {
            using (var _hc = SetupMocks())
            {
                var publishCCCommand = new CodeCoverageCommandExtension();
                publishCCCommand.Initialize(_hc);
                var command = new Command("codecoverage", "publish");
                command.Properties.Add("codecoveragetool", "InvalidTool");
                command.Properties.Add("summaryfile", "a.xml");
                Assert.Throws<ArgumentException>(() => publishCCCommand.ProcessCommand(_ec.Object, command));
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        public void Publish_CoberturaNewIndexFile()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), "reportDirectory");
                var coberturaXml = Path.Combine(reportDirectory, "coberturaValid.xml");

                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(coberturaXml, CodeCoverageTestConstants.ValidCoberturaXmlLocalized);
                    File.WriteAllText((Path.Combine(reportDirectory, "index.html")), string.Empty);
                    File.WriteAllText((Path.Combine(reportDirectory, "frame-summary.html")), string.Empty);

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "cobertura");
                    command.Properties.Add("summaryfile", coberturaXml);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    Assert.Equal(0, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageSummaryAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<IEnumerable<CodeCoverageStatistics>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.Is<bool>(browsable => browsable == true), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                    Assert.True(File.Exists(Path.Combine(reportDirectory, "frame-summary.html")));
                    Assert.True(File.Exists(Path.Combine(reportDirectory, "indexnew.html")));

                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        public void Publish_WithIndexHtmFileinReportDirectory()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), "reportDirectory");
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText((Path.Combine(reportDirectory, "index.htm")), string.Empty);

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    Assert.Equal(0, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageSummaryAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<IEnumerable<CodeCoverageStatistics>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.Is<bool>(browsable => browsable == true), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                    Assert.True(File.Exists(Path.Combine(reportDirectory, "index.html")));
                    Assert.True(File.Exists(Path.Combine(reportDirectory, "index.htm")));
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        public void Publish_WithIndexHtmAndHtmlFileInReportDirectory()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), "reportDirectory");
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText((Path.Combine(reportDirectory, "index.htm")), string.Empty);
                    File.WriteAllText((Path.Combine(reportDirectory, "index.html")), string.Empty);

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    Assert.Equal(0, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageSummaryAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<IEnumerable<CodeCoverageStatistics>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.Is<bool>(browsable => browsable == true), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                    Assert.True(File.Exists(Path.Combine(reportDirectory, "index.html")));
                    Assert.True(File.Exists(Path.Combine(reportDirectory, "index.htm")));
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishesCCFilesWhenCodeCoverageDataIsNull()
        {
            using (var _hc = SetupMocks())
            {
                var summaryFile = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(summaryFile, "test");
                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    _mocksummaryReader.Setup(x => x.GetCodeCoverageSummary(It.IsAny<IExecutionContext>(), It.IsAny<string>()))
                    .Returns((List<CodeCoverageStatistics>)null);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    Assert.Equal(1, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.IsAny<bool>(), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                }
                finally
                {
                    File.Delete(summaryFile);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCCFilesWithOnlyReportDirectoryInput()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), "reportDirectory");
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    Assert.Equal(0, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageSummaryAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<IEnumerable<CodeCoverageStatistics>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(),
                        It.Is<List<Tuple<string, string>>>(files => files.Count == 1), It.IsAny<bool>(), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCCFilesWithOnlyAdditionalFilesInput()
        {
            using (var _hc = SetupMocks())
            {
                var summaryFile = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(summaryFile, "test");
                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("additionalcodecoveragefiles", summaryFile);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    _ec.Verify(x => x.TranslateToHostPath(summaryFile, VsoPathTranslationSource.CodeCoveragePublishSummaryFile), Times.Once);
                    _ec.Verify(x => x.TranslateToHostPath(null, VsoPathTranslationSource.CodeCoveragePublishReportDirectory), Times.Once);
                    _ec.Verify(x => x.TranslateToHostPath(summaryFile, VsoPathTranslationSource.CodeCoveragePublishAdditionalFiles), Times.Once);
                    Assert.Equal(0, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageSummaryAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<IEnumerable<CodeCoverageStatistics>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(),
                        It.Is<List<Tuple<string, string>>>(files => files.Count == 2), It.IsAny<bool>(), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                }
                finally
                {
                    File.Delete(summaryFile);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void PublishCCWithBothReportDirectoryAndAdditioanlFilesInputs()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), "reportDirectory");
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    command.Properties.Add("additionalcodecoveragefiles", summaryFile);
                    publishCCCommand.ProcessCommand(_ec.Object, command);
                    _ec.Verify(x => x.TranslateToHostPath(summaryFile, VsoPathTranslationSource.CodeCoveragePublishSummaryFile), Times.Once);
                    _ec.Verify(x => x.TranslateToHostPath(reportDirectory, VsoPathTranslationSource.CodeCoveragePublishReportDirectory), Times.Once);
                    _ec.Verify(x => x.TranslateToHostPath(summaryFile, VsoPathTranslationSource.CodeCoveragePublishAdditionalFiles), Times.Once);
                    Assert.Equal(0, _warnings.Count);
                    Assert.Equal(0, _errors.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageSummaryAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<IEnumerable<CodeCoverageStatistics>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(),
                        It.Is<List<Tuple<string, string>>>(files => files.Count == 2), It.IsAny<bool>(), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()));
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void Publish_CoberturaFrameSummaryRejectedByValidator_LeavesReportUntouched()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                var indexFile = Path.Combine(reportDirectory, "index.html");
                var frameSummary = Path.Combine(reportDirectory, "frame-summary.html");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText(indexFile, "original index");
                    File.WriteAllText(frameSummary, "frame summary");

                    var validated = new List<string>();
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(path =>
                    {
                        validated.Add(path);
                        if (path == frameSummary)
                        {
                            throw new InvalidOperationException("outside work");
                        }

                        return path;
                    });

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "cobertura");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    Assert.Contains(frameSummary, validated);
                    Assert.Equal("original index", File.ReadAllText(indexFile));
                    Assert.False(File.Exists(Path.Combine(reportDirectory, "indexnew.html")));
                    Assert.Equal(1, _warnings.Count);
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void Publish_IndexHtmRejectedByValidator_DoesNotCopyToIndexHtml()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                var indexHtm = Path.Combine(reportDirectory, "index.htm");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText(indexHtm, "htm index");

                    var validated = new List<string>();
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(path =>
                    {
                        validated.Add(path);
                        if (path == indexHtm)
                        {
                            throw new InvalidOperationException("outside work");
                        }

                        return path;
                    });

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    Assert.Contains(indexHtm, validated);
                    Assert.False(File.Exists(Path.Combine(reportDirectory, "index.html")));
                    Assert.Equal(1, _warnings.Count);
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void Publish_ValidatorAcceptsSources_CopiesIndexHtmAndPassesSameValidatorToPublisher()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                var indexHtm = Path.Combine(reportDirectory, "index.htm");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText(indexHtm, "htm index");

                    var validated = new List<string>();
                    Func<string, string> validator = path =>
                    {
                        validated.Add(path);
                        return path;
                    };
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(validator);

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    Assert.Contains(indexHtm, validated);
                    Assert.Contains(Path.Combine(reportDirectory, "index.html"), validated);
                    Assert.Contains(validated, p => Path.GetFileName(p) == "summary.xml" && p != summaryFile);
                    Assert.Equal("htm index", File.ReadAllText(Path.Combine(reportDirectory, "index.html")));
                    Assert.Equal(0, _warnings.Count);
                    _ec.Verify(x => x.CreateContainmentValidator(), Times.Once);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.IsAny<bool>(), It.Is<Func<string, string>>(v => ReferenceEquals(v, validator)), It.IsAny<CancellationToken>()));
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void Publish_SummaryDestinationRejectedByValidator_DoesNotCopySummaryOrPublishFiles()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");

                    var validated = new List<string>();
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(path =>
                    {
                        validated.Add(path);
                        if (Path.GetFileName(path) == "summary.xml" && path != summaryFile)
                        {
                            throw new InvalidOperationException("outside work");
                        }

                        return path;
                    });

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    var destinationSummary = Assert.Single(validated);
                    Assert.False(File.Exists(destinationSummary));
                    Assert.False(Directory.Exists(Path.GetDirectoryName(destinationSummary)));
                    Assert.Equal(1, _warnings.Count);
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.IsAny<bool>(), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void Publish_IndexHtmlDestinationRejectedByValidator_DoesNotCopyIndexHtm()
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                var indexHtm = Path.Combine(reportDirectory, "index.htm");
                var indexHtml = Path.Combine(reportDirectory, "index.html");
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText(indexHtm, "htm index");

                    var validated = new List<string>();
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(path =>
                    {
                        validated.Add(path);
                        if (path == indexHtml)
                        {
                            throw new InvalidOperationException("outside work");
                        }

                        return path;
                    });

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    Assert.Contains(indexHtm, validated);
                    Assert.Contains(indexHtml, validated);
                    Assert.False(File.Exists(indexHtml));
                    Assert.Equal(1, _warnings.Count);
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        [InlineData("index.html")]
        [InlineData("indexnew.html")]
        public void Publish_CoberturaIndexDestinationRejectedByValidator_LeavesReportUntouched(string rejectedFileName)
        {
            using (var _hc = SetupMocks())
            {
                var reportDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(reportDirectory, "summary.xml");
                var indexFile = Path.Combine(reportDirectory, "index.html");
                var frameSummary = Path.Combine(reportDirectory, "frame-summary.html");
                var rejectedPath = Path.Combine(reportDirectory, rejectedFileName);
                try
                {
                    Directory.CreateDirectory(reportDirectory);
                    File.WriteAllText(summaryFile, "test");
                    File.WriteAllText(indexFile, "original index");
                    File.WriteAllText(frameSummary, "frame summary");

                    var validated = new List<string>();
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(path =>
                    {
                        validated.Add(path);
                        if (path == rejectedPath)
                        {
                            throw new InvalidOperationException("outside work");
                        }

                        return path;
                    });

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "cobertura");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", reportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    Assert.Contains(rejectedPath, validated);
                    Assert.Equal("original index", File.ReadAllText(indexFile));
                    Assert.False(File.Exists(Path.Combine(reportDirectory, "indexnew.html")));
                    Assert.Equal(1, _warnings.Count);
                }
                finally
                {
                    Directory.Delete(reportDirectory, true);
                }
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "PublishCodeCoverage")]
        public void Publish_FallbackReportDirectory_DoesNotValidateAgentCreatedTempPaths()
        {
            using (var _hc = SetupMocks())
            {
                var summaryDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("D"));
                var summaryFile = Path.Combine(summaryDirectory, "summary.xml");
                var missingReportDirectory = Path.Combine(summaryDirectory, "missing");
                try
                {
                    Directory.CreateDirectory(summaryDirectory);
                    File.WriteAllText(summaryFile, "test");

                    var validated = new List<string>();
                    _ec.Setup(x => x.CreateContainmentValidator()).Returns(path =>
                    {
                        validated.Add(path);
                        throw new InvalidOperationException("outside work");
                    });

                    var publishCCCommand = new CodeCoverageCommandExtension();
                    publishCCCommand.Initialize(_hc);
                    var command = new Command("codecoverage", "publish");
                    command.Properties.Add("codecoveragetool", "mockCCTool");
                    command.Properties.Add("summaryfile", summaryFile);
                    command.Properties.Add("reportdirectory", missingReportDirectory);
                    publishCCCommand.ProcessCommand(_ec.Object, command);

                    Assert.True(validated.Count == 0, string.Join(", ", validated));
                    _mockCodeCoveragePublisher.Verify(x => x.PublishCodeCoverageFilesAsync(It.IsAny<IAsyncCommandContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<List<Tuple<string, string>>>(), It.IsAny<bool>(), It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
                }
                finally
                {
                    Directory.Delete(summaryDirectory, true);
                }
            }
        }
        #endregion

        private TestHostContext SetupMocks([CallerMemberName] string name = "")
        {
            var _hc = new TestHostContext(this, name);
            _hc.SetSingleton(new TaskRestrictionsChecker() as ITaskRestrictionsChecker);
            _codeCoverageStatistics = new List<CodeCoverageStatistics> { new CodeCoverageStatistics { Label = "label", Covered = 10, Total = 10, Position = 1 } };
            _mocksummaryReader = new Mock<ICodeCoverageSummaryReader>();
            if (name.StartsWith("Publish_Cobertura", StringComparison.Ordinal))
            {
                _mocksummaryReader.Setup(x => x.Name).Returns("cobertura");
            }
            else _mocksummaryReader.Setup(x => x.Name).Returns("mockCCTool");
            _mocksummaryReader.Setup(x => x.GetCodeCoverageSummary(It.IsAny<IExecutionContext>(), It.IsAny<string>()))
                .Returns(_codeCoverageStatistics);
            _hc.SetSingleton(_mocksummaryReader.Object);

            _mockExtensionManager = new Mock<IExtensionManager>();
            _mockExtensionManager.Setup(x => x.GetExtensions<ICodeCoverageSummaryReader>()).Returns(new List<ICodeCoverageSummaryReader> { _mocksummaryReader.Object });
            _hc.SetSingleton(_mockExtensionManager.Object);

            _mockCodeCoveragePublisher = new Mock<ICodeCoveragePublisher>();
            _hc.SetSingleton(_mockCodeCoveragePublisher.Object);

            _mockCommandContext = new Mock<IAsyncCommandContext>();
            _hc.EnqueueInstance(_mockCommandContext.Object);

            var endpointAuthorization = new EndpointAuthorization()
            {
                Scheme = EndpointAuthorizationSchemes.OAuth
            };
            List<string> warnings;
            _variables = new Variables(_hc, new Dictionary<string, VariableValue>(), out warnings);
            _variables.Set("build.buildId", "1");
            _variables.Set("build.containerId", "1");
            _variables.Set("system.teamProjectId", "46075F24-A6B9-447E-BEF0-E1D5592D9E39");
            _variables.Set("system.hostType", "build");
            endpointAuthorization.Parameters[EndpointAuthorizationParameters.AccessToken] = "accesstoken";

            _ec = new Mock<IExecutionContext>();
            _ec.Setup(x => x.Restrictions).Returns(new List<TaskRestrictions>());
            _ec.Setup(x => x.Endpoints).Returns(new List<ServiceEndpoint> { new ServiceEndpoint { Url = new Uri("http://dummyurl"), Name = WellKnownServiceEndpointNames.SystemVssConnection, Authorization = endpointAuthorization } });
            _ec.Setup(x => x.Variables).Returns(_variables);
            _ec.Setup(x => x.TranslateToHostPath(It.IsAny<string>(), It.IsAny<VsoPathTranslationSource>()))
                .Returns((string path, VsoPathTranslationSource source) => path);
            var asyncCommands = new List<IAsyncCommandContext>();
            _ec.Setup(x => x.AsyncCommands).Returns(asyncCommands);
            _ec.Setup(x => x.GetHostContext()).Returns(_hc);
            _ec.Setup(x => x.AddIssue(It.IsAny<Issue>()))
            .Callback<Issue>
            ((issue) =>
            {
                if (issue.Type == IssueType.Warning)
                {
                    _warnings.Add(issue.Message);
                }
                else if (issue.Type == IssueType.Error)
                {
                    _errors.Add(issue.Message);
                }
            });

            return _hc;
        }

    }
}
