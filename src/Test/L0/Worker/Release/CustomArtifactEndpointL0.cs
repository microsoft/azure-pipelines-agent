// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Services.Agent.Worker;
using Microsoft.VisualStudio.Services.Agent.Worker.Release;
using Microsoft.VisualStudio.Services.Agent.Worker.Release.Artifacts;
using Microsoft.VisualStudio.Services.Agent.Worker.Release.Artifacts.Definition;
using Microsoft.VisualStudio.Services.ServiceEndpoints.WebApi;
using Microsoft.VisualStudio.Services.ServiceEndpoints.Common;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;
using LegacyEndpoint = Microsoft.TeamFoundation.DistributedTask.WebApi.ServiceEndpoint;
using LegacyAuthorization = Microsoft.TeamFoundation.DistributedTask.WebApi.EndpointAuthorization;
using LegacyHeader = Microsoft.TeamFoundation.DistributedTask.WebApi.AuthorizationHeader;

namespace Microsoft.VisualStudio.Services.Agent.Tests.Worker.Release
{
    public sealed class CustomArtifactEndpointL0
    {
        [Theory]
        [InlineData("Metadata")]
        [InlineData("mEtAdAtA")]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void TokenAuthorizationRejectsForbiddenHeaders(string headerName)
        {
            var endpoint = CreateEndpoint("Token");
            endpoint.Authorization.Parameters.Add("token", "secret");
            var headers = new List<AuthorizationHeader>
            {
                new AuthorizationHeader { Name = headerName, Value = "true" },
                new AuthorizationHeader { Name = "Authorization", Value = "Bearer {{endpoint.token}}" }
            };
            var request = CreateRequest();
            var warnings = new List<string>();

            CustomArtifactEndpoint.AuthorizeRequest(request, endpoint, headers, warnings.Add);

            Assert.Null(request.Headers["Metadata"]);
            Assert.Equal("Bearer secret", request.Headers["Authorization"]);
            Assert.Single(warnings);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void NoneAuthorizationDoesNotAddHeaders()
        {
            var request = CreateRequest();
            CustomArtifactEndpoint.AuthorizeRequest(request, CreateEndpoint("None"), null, _ => { });
            Assert.Empty(request.Headers.AllKeys);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void UnknownAuthorizationSchemeIsRejected()
        {
            Assert.Throws<NotSupportedException>(() =>
                CustomArtifactEndpoint.AuthorizeRequest(CreateRequest(), CreateEndpoint("unknown"), null, _ => { }));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void TokenAuthorizationExpandsHashHelper()
        {
            var request = CreateRequest();
            var headers = new List<AuthorizationHeader>
            {
                new AuthorizationHeader { Name = "X-Content-Hash", Value = "{{ #getHashedPayload }}" }
            };

            CustomArtifactEndpoint.AuthorizeRequest(request, CreateEndpoint("Token"), headers, _ => { });

            Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", request.Headers["X-Content-Hash"]);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void TokenAuthorizationExpandsAwsSigningHelper()
        {
            var endpoint = CreateEndpoint("Token");
            endpoint.Data.Add("region", "us-east-1");
            endpoint.Authorization.Parameters.Add("username", "access-key");
            endpoint.Authorization.Parameters.Add("password", "secret-key");
            var request = CreateRequest();
            var headers = new List<AuthorizationHeader>
            {
                new AuthorizationHeader
                {
                    Name = "Authorization",
                    Value = "{{ #getAuthorizationHeader { 'UserName':'endpoint.username', 'Password':'endpoint.password', 'method':'GET' } }}"
                }
            };

            CustomArtifactEndpoint.AuthorizeRequest(request, endpoint, headers, _ => { });

            Assert.Matches(@"^AWS4-HMAC-SHA256 Credential=access-key/\d{8}/us-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=[0-9a-f]{64}$", request.Headers["Authorization"]);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void AwsSigningMatchesKnownSignature()
        {
            var endpoint = CreateEndpoint("Token");
            endpoint.Authorization.Parameters.Add("username", "access-key");
            endpoint.Authorization.Parameters.Add("password", "secret-key");
            var arguments = new BearerTokenArgument
            {
                UserName = "endpoint.username",
                Password = "endpoint.password",
                Method = "GET"
            };
            var context = JObject.FromObject(new
            {
                endpoint = new { region = "us-east-1" },
                request = new { Method = "GET", Host = "example.test", AbsolutePath = "/artifact", Query = "" }
            });

            string value = CustomArtifactEndpoint.CreateAwsAuthorization(
                arguments, context, endpoint, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

            Assert.Equal("AWS4-HMAC-SHA256 Credential=access-key/20260102/us-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=49f78659df09c2fb52f15f47192206e2ee496a52902d920bf347d78735f6e2cc", value);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task TokenHelperRequestsAndUsesABearerToken()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                using NetworkStream stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = new StringBuilder();
                string line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(timeout.Token)))
                {
                    request.AppendLine(line);
                }

                byte[] body = Encoding.UTF8.GetBytes("{\"token\":\"returned-token\"}");
                byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, timeout.Token);
                await stream.WriteAsync(body, timeout.Token);
                return request.ToString();
            }, timeout.Token);

            var endpoint = CreateEndpoint("Token");
            endpoint.Url = new Uri($"http://127.0.0.1:{port}/");
            const string username = "user";
            const string password = "password";
            endpoint.Authorization.Parameters.Add("username", username);
            endpoint.Authorization.Parameters.Add("password", password);
            var headers = new List<AuthorizationHeader>
            {
                new AuthorizationHeader
                {
                    Name = "Authorization",
                    Value = "Bearer {{ #getTokenUsingBasicAuth { 'UserName':'endpoint.username', 'Password':'endpoint.password', 'authServerUrl':'endpoint.url/token', 'resultSelector':'jsonpath:$.token' } }}"
                }
            };
            var request = CreateRequest();

            CustomArtifactEndpoint.AuthorizeRequest(request, endpoint, headers, _ => { });

            Assert.Equal("Bearer returned-token", request.Headers["Authorization"]);
            string requestText = await server;
            string expectedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            Assert.Contains($"Authorization: Basic {expectedCredentials}", requestText);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task TokenHelperRejectsOversizedResponseWithoutContentLength()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                using NetworkStream stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token)))
                {
                }

                string json = "{\"token\":\"" + new string('a', BearerTokenArgument.MaxBodySizeSupported) + "\"}";
                byte[] response = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n" + json);
                await stream.WriteAsync(response, timeout.Token);
            }, timeout.Token);

            var endpoint = CreateEndpoint("Token");
            endpoint.Url = new Uri($"http://127.0.0.1:{port}/");
            endpoint.Authorization.Parameters.Add("username", "user");
            endpoint.Authorization.Parameters.Add("password", "password");
            var headers = new List<AuthorizationHeader>
            {
                new AuthorizationHeader
                {
                    Name = "Authorization",
                    Value = "Bearer {{ #getTokenUsingBasicAuth { 'UserName':'endpoint.username', 'Password':'endpoint.password', 'authServerUrl':'endpoint.url/token', 'resultSelector':'jsonpath:$.token' } }}"
                }
            };

            var error = Assert.Throws<InvalidOperationException>(() =>
                CustomArtifactEndpoint.AuthorizeRequest(CreateRequest(), endpoint, headers, _ => { }));

            Assert.Contains("token response exceeds the allowed size", error.Message);
            await server;
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void EmptyQueryUrlEvaluatesTheResultTemplateWithoutARequest()
        {
            using var host = new TestHostContext(this);
            var result = CustomArtifactEndpoint.Query(
                host, CreateEndpoint("None"), null, null, "static-value", null,
                new Dictionary<string, string>(), _ => { });

            Assert.Equal(new[] { "static-value" }, result);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public void QueryUrlMustBeginWithTheEndpointPlaceholder()
        {
            using var host = new TestHostContext(this);
            Assert.Throws<ServiceEndpointException>(() => CustomArtifactEndpoint.Query(
                host, CreateEndpoint("None"), "https://example.test/items", null, null, null,
                new Dictionary<string, string>(), _ => { }));
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task QueryUsesAgentNetworkAndTransformsTheResponse()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                using NetworkStream stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = new StringBuilder();
                string line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(timeout.Token)))
                {
                    request.AppendLine(line);
                }

                byte[] body = Encoding.UTF8.GetBytes("{\"value\":[{\"name\":\"one\"},{\"name\":\"two\"}]}");
                byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, timeout.Token);
                await stream.WriteAsync(body, timeout.Token);
                return request.ToString();
            }, timeout.Token);

            var endpoint = CreateEndpoint("Token");
            endpoint.Url = new Uri($"http://127.0.0.1:{port}/");
            endpoint.Authorization.Parameters.Add("token", "secret");
            var warnings = new List<string>();
            var headers = new List<AuthorizationHeader>
            {
                new AuthorizationHeader { Name = "Metadata", Value = "true" },
                new AuthorizationHeader { Name = "Authorization", Value = "Bearer {{endpoint.token}}" }
            };
            using var host = new TestHostContext(this);
            var result = CustomArtifactEndpoint.Query(host, endpoint, "{{endpoint.url}}items",
                "jsonpath:$.value[*]", "{{{name}}}", headers, new Dictionary<string, string>(), warnings.Add);

            Assert.Equal(new[] { "one", "two" }, result);
            string requestText = await server;
            Assert.Contains("GET /items HTTP/1.1", requestText);
            Assert.Contains("Authorization: Bearer secret", requestText);
            Assert.DoesNotContain("Metadata:", requestText, StringComparison.OrdinalIgnoreCase);
            Assert.Single(warnings);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task CustomArtifactQueryUsesConfiguredAgentProxy()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var proxyRequest = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                using NetworkStream stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string firstLine = await reader.ReadLineAsync(timeout.Token);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token)))
                {
                }

                byte[] body = Encoding.UTF8.GetBytes("{\"value\":[]}");
                byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, timeout.Token);
                await stream.WriteAsync(body, timeout.Token);
                return firstLine;
            }, timeout.Token);

            using var host = new TestHostContext(this);
            var proxy = new Mock<IVstsAgentWebProxy>();
            proxy.Setup(x => x.WebProxy).Returns(new WebProxy($"http://127.0.0.1:{port}"));
            host.SetSingleton(proxy.Object);
            host.SetSingleton(new Mock<IAgentCertificateManager>().Object);
            var artifact = new CustomArtifact();
            artifact.Initialize(host);
            var definition = new ArtifactDefinition
            {
                Details = new CustomArtifactDetails
                {
                    Endpoint = new LegacyEndpoint
                    {
                        Url = new Uri("http://artifact.invalid/"),
                        Authorization = new LegacyAuthorization { Scheme = "None" }
                    },
                    ArtifactsUrl = "{{endpoint.url}}artifacts",
                    ResultSelector = "jsonpath:$.value[*]",
                    ResultTemplate = "{{{name}}}",
                    ArtifactVariables = new Dictionary<string, string>()
                }
            };

            await artifact.DownloadAsync(new Mock<IExecutionContext>().Object, definition, "destination");

            Assert.Equal("GET http://artifact.invalid/artifacts HTTP/1.1", await proxyRequest);
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task CustomArtifactChecksVersionAndAuthorizesZipDownload()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var server = Task.Run(async () =>
            {
                var requests = new List<string>();
                for (int i = 0; i < 3; i++)
                {
                    using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                    using NetworkStream stream = connection.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var request = new StringBuilder();
                    string line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(timeout.Token)))
                    {
                        request.AppendLine(line);
                    }

                    requests.Add(request.ToString());
                    string json = i == 0 ? "{\"value\":[{\"version\":\"v1\"}]}"
                        : i == 1 ? $"{{\"value\":[{{\"url\":\"http://127.0.0.1:{port}/download\"}}]}}"
                        : "zip bytes";
                    byte[] body = Encoding.UTF8.GetBytes(json);
                    byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(response, timeout.Token);
                    await stream.WriteAsync(body, timeout.Token);
                }

                return requests;
            }, timeout.Token);

            using var host = new TestHostContext(this);
            var executionContext = new Mock<IExecutionContext>();
            var downloader = new Mock<IZipStreamDownloader>();
            downloader.Setup(x => x.DownloadFromStream(executionContext.Object, It.IsAny<Stream>(), "", "", "destination"))
                .ReturnsAsync(1);
            host.SetSingleton(downloader.Object);
            var artifact = new CustomArtifact();
            artifact.Initialize(host);
            var endpointAuthorization = new LegacyAuthorization { Scheme = "Token" };
            endpointAuthorization.Parameters.Add("token", "secret");
            var definition = new ArtifactDefinition
            {
                Version = "v1",
                Details = new CustomArtifactDetails
                {
                    Endpoint = new LegacyEndpoint
                    {
                        Url = new Uri($"http://127.0.0.1:{port}/"),
                        Authorization = endpointAuthorization
                    },
                    VersionsUrl = "{{endpoint.url}}versions",
                    VersionsResultSelector = "jsonpath:$.value[*]",
                    VersionsResultTemplate = "{\"Value\":\"{{{version}}}\"}",
                    ArtifactsUrl = "{{endpoint.url}}artifacts",
                    ResultSelector = "jsonpath:$.value[*]",
                    ResultTemplate = "{\"DownloadUrl\":\"{{{url}}}\",\"StreamType\":\"Zip\"}",
                    ArtifactVariables = new Dictionary<string, string> { ["definition"] = "example" },
                    AuthorizationHeaders = new List<LegacyHeader>
                    {
                        new LegacyHeader { Name = "Authorization", Value = "Bearer {{endpoint.token}}" },
                        new LegacyHeader { Name = "Metadata", Value = "true" }
                    }
                }
            };

            await artifact.DownloadAsync(executionContext.Object, definition, "destination");

            var requests = await server;
            Assert.Contains("GET /versions HTTP/1.1", requests[0]);
            Assert.Contains("GET /artifacts HTTP/1.1", requests[1]);
            Assert.Contains("GET /download HTTP/1.1", requests[2]);
            foreach (string request in requests)
            {
                Assert.Contains("Authorization: Bearer secret", request);
                Assert.DoesNotContain("Metadata:", request, StringComparison.OrdinalIgnoreCase);
            }

            downloader.Verify(x => x.DownloadFromStream(executionContext.Object, It.IsAny<Stream>(), "", "", "destination"), Times.Once);
        }

        private static ServiceEndpoint CreateEndpoint(string scheme)
        {
            return new ServiceEndpoint
            {
                Url = new Uri("https://example.test/"),
                Authorization = new EndpointAuthorization { Scheme = scheme }
            };
        }

        private static HttpWebRequest CreateRequest()
        {
#pragma warning disable SYSLIB0014
            return (HttpWebRequest)WebRequest.Create("https://example.test/artifact");
#pragma warning restore SYSLIB0014
        }
    }
}
