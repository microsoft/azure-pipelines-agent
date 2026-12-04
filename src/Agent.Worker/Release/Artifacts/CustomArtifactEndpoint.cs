// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Services.ServiceEndpoints.Common;
using Microsoft.VisualStudio.Services.ServiceEndpoints.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.VisualStudio.Services.Agent.Worker.Release.Artifacts
{
    internal static class CustomArtifactEndpoint
    {
        internal static IEnumerable<string> Query(
            ServiceEndpoint endpoint,
            string url,
            string selectorExpression,
            string resultTemplate,
            List<AuthorizationHeader> headers,
            Dictionary<string, string> variables,
            Action<string> warning)
        {
            JToken context = EndpointMustacheHelper.CreateReplacementContext(endpoint, variables);
            var resolver = new EndpointStringResolver(context);

            if (string.IsNullOrEmpty(url))
            {
                string value = resolver.ResolveVariablesInDollarFormat(endpoint, resultTemplate, variables);
                return new[] { resolver.ResolveVariablesInMustacheFormat(value) };
            }

            if (!url.StartsWith("{{endpoint.url}}", StringComparison.Ordinal) &&
                !url.StartsWith("{{{endpoint.url}}}", StringComparison.Ordinal))
            {
                throw new ServiceEndpointException("The custom artifact URL must start with the service endpoint URL.");
            }

            var selector = ResponseSelectorFactory.GetResponseSelector(selectorExpression, null, resultTemplate, context, null, null);
            url = resolver.ResolveVariablesInDollarFormat(endpoint, url, variables);
            url = resolver.ResolveVariablesInMustacheFormat(url);

#pragma warning disable SYSLIB0014
            var request = (HttpWebRequest)WebRequest.Create(url);
#pragma warning restore SYSLIB0014
            request.Method = "GET";
            selector.AddHeaders(request);
            RemoveForbiddenHeaders(request, warning);
            AuthorizeRequest(request, endpoint, headers, warning);

            using var handler = new HttpClientHandler();
            handler.ClientCertificates.AddRange(request.ClientCertificates);
#pragma warning disable CA5399 // Match the previous endpoint client's certificate validation behavior.
            using var client = new HttpClient(handler);
#pragma warning restore CA5399
            using var message = new HttpRequestMessage(HttpMethod.Get, request.RequestUri);
            if (!string.IsNullOrEmpty(request.Accept) &&
                !message.Headers.TryAddWithoutValidation("Accept", request.Accept))
            {
                throw new InvalidOperationException("Unable to add the custom artifact request Accept header.");
            }

            foreach (string name in request.Headers.AllKeys)
            {
                if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!message.Headers.TryAddWithoutValidation(name, request.Headers[name]))
                {
                    throw new InvalidOperationException($"Unable to add custom artifact request header '{name}'.");
                }
            }

            try
            {
                using var response = client.SendAsync(message).GetAwaiter().GetResult();
                return selector.Select(response).Result.ToArray();
            }
            catch (HttpRequestException ex)
            {
                throw new ServiceEndpointException("The custom artifact endpoint request failed.", ex);
            }
            catch (TaskCanceledException ex)
            {
                throw new ServiceEndpointException("The custom artifact endpoint request timed out.", ex);
            }
        }

        internal static void AuthorizeRequest(
            HttpWebRequest request,
            ServiceEndpoint endpoint,
            IList<AuthorizationHeader> headers,
            Action<string> warning)
        {
            string scheme = endpoint.Authorization.Scheme;
            if (string.Equals(scheme, EndpointAuthorizationSchemes.None, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.Equals(scheme, EndpointAuthorizationSchemes.Token, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(scheme, EndpointAuthorizationSchemes.UsernamePassword, StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException($"Unsupported custom artifact authorization scheme '{scheme}'.");
            }

            ArgumentNullException.ThrowIfNull(headers);
            var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var distinctPairs = new HashSet<KeyValuePair<string, string>>();
            foreach (var item in endpoint.Data.Concat(endpoint.Authorization.Parameters))
            {
                if (distinctPairs.Add(item))
                {
                    data.Add(item.Key, item.Value);
                }
            }

            var requestData = new Dictionary<string, string>
            {
                ["Method"] = request.Method,
                ["Host"] = request.Host,
                ["AbsolutePath"] = request.RequestUri.AbsolutePath,
                ["Query"] = request.RequestUri.Query
            };
            var context = JObject.FromObject(new { endpoint = data, request = requestData });
            var engine = new MustacheTemplateEngine();
            DateTime now = DateTime.UtcNow;
            engine.RegisterHelper("#getCurrentUTCDate", (_, _) => now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
            engine.RegisterHelper("#getHashedPayload", (_, _) => Sha256(string.Empty));
            engine.RegisterHelper("#getAuthorizationHeader", (expression, evaluationContext) => CreateAwsAuthorization(
                JsonConvert.DeserializeObject<BearerTokenArgument>(expression.Expression.Trim()),
                JObject.FromObject(evaluationContext.ReplacementObject), endpoint, now));
            engine.RegisterHelper("#getTokenUsingBasicAuth", (expression, _) => FetchToken(expression, endpoint));

            foreach (AuthorizationHeader header in headers)
            {
                string name = header.Name.Trim();
                if (ForbiddenHeaderNames.Contains(name))
                {
                    warning($"Skipping forbidden custom artifact header '{name}'.");
                    continue;
                }

                string value = engine.EvaluateTemplate(header.Value.Trim(), context);
                if (string.Equals(name, "Accept", StringComparison.OrdinalIgnoreCase))
                {
                    request.Accept = value;
                }
                else if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    request.ContentType = value;
                }
                else
                {
                    request.Headers[name] = value;
                }
            }
        }

        private static void RemoveForbiddenHeaders(HttpWebRequest request, Action<string> warning)
        {
            foreach (string name in request.Headers.AllKeys)
            {
                if (ForbiddenHeaderNames.Contains(name))
                {
                    request.Headers.Remove(name);
                    warning($"Skipping forbidden custom artifact header '{name}'.");
                }
            }
        }

        private static string Sha256(string text)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        private static byte[] Sign(byte[] key, string text)
        {
            return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
        }

        internal static string CreateAwsAuthorization(BearerTokenArgument arguments, JObject values, ServiceEndpoint endpoint, DateTime now)
        {
            ValidateMethod(arguments.Method);
            string region = values["endpoint"]["region"].ToString();
            string method = values["request"]["Method"].ToString();
            string host = values["request"]["Host"].ToString();
            string path = values["request"]["AbsolutePath"].ToString();
            string query = values["request"]["Query"].ToString().TrimStart('?');
            string day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string timestamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            string payloadHash = Sha256(string.Empty);
            string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
            string canonicalHeaders = $"host:{host.Trim()}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{timestamp}\n";
            string canonicalRequest = $"{method}\n{path}\n{query}\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
            string scope = $"{day}/{region}/s3/aws4_request";
            string toSign = $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{Sha256(canonicalRequest)}";
            byte[] key = Encoding.UTF8.GetBytes("AWS4" + arguments.GetPassword(endpoint));
            key = Sign(key, day);
            key = Sign(key, region);
            key = Sign(key, "s3");
            key = Sign(key, "aws4_request");
            string signature = Convert.ToHexString(Sign(key, toSign)).ToLowerInvariant();
            return $"AWS4-HMAC-SHA256 Credential={arguments.GetUserName(endpoint)}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}";
        }

        private static string FetchToken(MustacheTemplatedExpression expression, ServiceEndpoint endpoint)
        {
            var arguments = JsonConvert.DeserializeObject<BearerTokenArgument>(expression.Expression.Trim());
            ValidateMethod(arguments.Method);
            if (!string.Equals(arguments.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The token request content type must be application/json.");
            }

            string body = arguments.GetBody(endpoint);
            if (body.Length > BearerTokenArgument.MaxBodySizeSupported)
            {
                throw new InvalidOperationException("The token request body exceeds the allowed size.");
            }

#pragma warning disable SYSLIB0014
            var request = (HttpWebRequest)WebRequest.Create(arguments.GetAuthServerUrl(endpoint));
#pragma warning restore SYSLIB0014
            request.Method = arguments.Method;
            request.ContentType = arguments.ContentType;
            string credentials = $"{arguments.GetUserName(endpoint)}:{arguments.GetPassword(endpoint)}";
            request.Headers[HttpRequestHeader.Authorization] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials));
            if (string.Equals(arguments.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                using Stream stream = request.GetRequestStreamAsync().GetAwaiter().GetResult();
                stream.Write(bytes, 0, bytes.Length);
            }

            HttpWebResponse response;
            try
            {
                response = (HttpWebResponse)request.GetResponseAsync().GetAwaiter().GetResult();
            }
            catch (WebException ex) when (arguments.IgnoreError && ex.Response != null)
            {
                ex.Response.Dispose();
                return string.Empty;
            }

            using (response)
            {
                if (response.ContentLength > BearerTokenArgument.MaxBodySizeSupported)
                {
                    throw new InvalidOperationException("The token response exceeds the allowed size.");
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return string.Empty;
                }

                using var content = new MemoryStream();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
                using Stream responseStream = response.GetResponseStream();
                byte[] buffer = new byte[8192];
                int bytesRead;
                while ((bytesRead = responseStream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, BearerTokenArgument.MaxBodySizeSupported + 1L - content.Length)),
                    timeout.Token).AsTask().GetAwaiter().GetResult()) != 0)
                {
                    content.Write(buffer, 0, bytesRead);
                    if (content.Length > BearerTokenArgument.MaxBodySizeSupported)
                    {
                        throw new InvalidOperationException("The token response exceeds the allowed size.");
                    }
                }

                content.Position = 0;
                using var reader = new StreamReader(content, Encoding.UTF8);
                string responseBody = reader.ReadToEnd();
                return JToken.Parse(responseBody).SelectToken(arguments.GetResultSelector()).ToString();
            }
        }

        private static void ValidateMethod(string method)
        {
            if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Unsupported token request method '{method}'.");
            }
        }
    }
}
