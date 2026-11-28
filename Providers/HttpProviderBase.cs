using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    internal abstract class HttpProviderBase : ICompletionProvider
    {
        protected static readonly HttpClient SharedHttp = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(2),
        };

        private readonly JObject _extraJson;

        protected HttpProviderBase(ProviderConfig config)
        {
            Config = config ?? throw new ArgumentNullException(nameof(config));
            _extraJson = JsonMerge.TryParseObject(config.ExtraRequestJson, out string error);
            if (error != null)
                Logger.Log("Provider", "extra request JSON ignored: " + error);
        }

        protected ProviderConfig Config { get; }

        public abstract ProviderCapabilities Capabilities { get; }

        protected abstract string ModelsPath { get; }

        protected virtual bool IsChatProvider => false;

        protected abstract JObject BuildPayload(CompletionRequest request);

        protected abstract string ParseCompletion(JObject body);

        protected abstract IEnumerable<string> ParseModels(JObject body);

        protected virtual bool IsStreamingResponse(HttpResponseMessage resp)
        {
            string mediaType = resp?.Content?.Headers?.ContentType?.MediaType;
            return string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        }

        protected virtual bool TryParseStreamLine(string line, out string delta, out bool done)
        {
            delta = null;
            done = false;
            return false;
        }

        protected virtual bool AcceptCompletion(string completion, CompletionRequest request) => true;

        public virtual async Task<string> CompleteAsync(CompletionRequest request, CancellationToken ct)
        {
            if (request == null) return null;
            if (string.IsNullOrWhiteSpace(Config.BaseUrl))
                throw new ProviderException("Server URL is not set.");
            if (string.IsNullOrWhiteSpace(Config.Model))
                throw new ProviderException("Model is not set.");

            JObject payload = BuildPayload(request);
            JsonMerge.Merge(payload, _extraJson);
            string url = Config.Url(Config.EndpointPath);

            using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, Config.TimeoutSeconds))))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
            {
                string payloadJson = payload.ToString(Formatting.None);

                Logger.Log("Http", $"POST {url} kind={Config.Kind} model={Config.Model} maxTokens={request.MaxTokens} timeout={Config.TimeoutSeconds}s");
                var sw = Stopwatch.StartNew();
                try
                {
                    using (var resp = await SendWithLoopbackFastPathAsync(
                        targetUrl =>
                        {
                            var msg = new HttpRequestMessage(HttpMethod.Post, targetUrl)
                            {
                                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
                            };
                            ApplyAuth(msg);
                            return msg;
                        },
                        url,
                        HttpCompletionOption.ResponseHeadersRead,
                        linked.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            string errBody = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            sw.Stop();
                            Logger.Log("Http", $"{(int)resp.StatusCode} in {sw.ElapsedMilliseconds}ms");
                            throw new ProviderException(DescribeError(resp, errBody));
                        }

                        string raw;
                        if (IsStreamingResponse(resp))
                        {
                            raw = await ReadStreamingCompletionAsync(resp, request, linked.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            raw = ParseCompletion(JObject.Parse(body));
                        }

                        sw.Stop();
                        Logger.Log("Http", $"{(int)resp.StatusCode} in {sw.ElapsedMilliseconds}ms");
                        Logger.Log("Http", "reply: " + Truncate((raw ?? string.Empty).Replace("\r", "\\r").Replace("\n", "\\n"), 300));
                        string completion = FimText.StripSentinels(raw ?? string.Empty);
                        return AcceptCompletion(completion, request) ? completion : string.Empty;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    Logger.Log("Http", $"timeout after {Config.TimeoutSeconds}s");
                    return null;
                }
                catch (HttpRequestException ex)
                {
                    Logger.LogException("Http", ex);
                    throw new ProviderException("Cannot reach server: " + ex.GetBaseException().Message);
                }
                catch (JsonReaderException ex)
                {
                    Logger.LogException("Http", ex);
                    throw new ProviderException("Server returned invalid JSON.");
                }
            }
        }

        private async Task<string> ReadStreamingCompletionAsync(HttpResponseMessage resp, CompletionRequest request, CancellationToken ct)
        {
            var sb = new StringBuilder();
            using (Stream stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            using (ct.Register(() => { try { stream.Dispose(); } catch { } }))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    string line;
                    try
                    {
                        line = await reader.ReadLineAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }
                    catch (IOException) when (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    if (line == null) break;
                    if (line.Length == 0) continue;

                    if (!TryParseStreamLine(line, out string delta, out bool done))
                        continue;

                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        if (ShouldStopEarly(sb.ToString(), request, IsChatProvider))
                            break;
                    }

                    if (done) break;
                }
            }

            string raw = sb.ToString();
            return IsChatProvider ? ChatPrompt.CleanReply(raw) : raw;
        }

        internal static bool ShouldStopEarly(string raw, CompletionRequest request, bool isChat)
        {
            if (string.IsNullOrEmpty(raw) || request == null) return false;

            if (FimText.IndexOfSentinel(raw) >= 0) return true;

            int maxLines = request.SingleLine ? 1 : (request.MaxLines > 0 ? request.MaxLines : int.MaxValue);
            if (maxLines == int.MaxValue) return false;

            if (isChat)
            {
                string trimmedStart = raw.TrimStart();
                if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
                {
                    int firstNl = trimmedStart.IndexOf('\n');
                    if (firstNl < 0) return false;
                    string inside = trimmedStart.Substring(firstNl + 1);
                    if (inside.IndexOf("```", StringComparison.Ordinal) >= 0) return true;
                    return CountNewlinesFrom(inside, 0) >= maxLines;
                }
            }

            int start = 0;
            if (request.AllowLeadingNewline)
            {
                int leadingNewlines = 0;
                while (start < raw.Length && (raw[start] == '\r' || raw[start] == '\n'))
                {
                    if (raw[start] == '\n') leadingNewlines++;
                    start++;
                }
                // Two or more blank lines with no code means the model has nothing to insert.
                if (leadingNewlines >= 2) return true;
                // Wait past a single leading newline so the model can emit the actual line.
                if (start >= raw.Length) return false;
            }

            return CountNewlinesFrom(raw, start) >= maxLines;
        }

        private static int CountNewlinesFrom(string s, int start)
        {
            int count = 0;
            for (int i = start; i < s.Length; i++)
            {
                if (s[i] == '\n') count++;
            }
            return count;
        }

        public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(Config.BaseUrl))
                throw new ProviderException("Server URL is not set.");

            string url = Config.Url(ModelsPath);
            Logger.Log("Http", $"GET {url}");
            try
            {
                using (var resp = await SendWithLoopbackFastPathAsync(
                    targetUrl =>
                    {
                        var msg = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                        ApplyAuth(msg);
                        return msg;
                    },
                    url,
                    HttpCompletionOption.ResponseContentRead,
                    ct).ConfigureAwait(false))
                {
                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Logger.Log("Http", $"{(int)resp.StatusCode}");
                    if (!resp.IsSuccessStatusCode)
                        throw new ProviderException(DescribeError(resp, body));

                    return ParseModels(JObject.Parse(body))
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
            }
            catch (HttpRequestException ex)
            {
                Logger.LogException("Http", ex);
                throw new ProviderException("Cannot reach server: " + ex.GetBaseException().Message);
            }
            catch (JsonReaderException ex)
            {
                Logger.LogException("Http", ex);
                throw new ProviderException("Server returned invalid JSON.");
            }
        }

        /// <summary>
        /// .NET Framework 4.7.2's HttpWebRequest lacks Happy Eyeballs: connecting to "localhost"
        /// on Windows tries IPv6 [::1] synchronously first and stalls ~2,000 ms on TCP SYN timeout
        /// whenever a local server (such as Ollama, LM Studio, or llama.cpp) binds only 127.0.0.1
        /// and the pooled socket was closed or cancelled. Prefer 127.0.0.1 first and transparently
        /// fall back to the original "localhost" URL if an IPv6-only listener refuses 127.0.0.1.
        /// </summary>
        protected static async Task<HttpResponseMessage> SendWithLoopbackFastPathAsync(
            Func<string, HttpRequestMessage> requestFactory,
            string url,
            HttpCompletionOption completionOption,
            CancellationToken ct)
        {
            string fastUrl = PreferLoopbackIpv4(url);
            if (!string.Equals(fastUrl, url, StringComparison.Ordinal))
            {
                try
                {
                    using (HttpRequestMessage fastReq = requestFactory(fastUrl))
                    {
                        return await SharedHttp.SendAsync(fastReq, completionOption, ct).ConfigureAwait(false);
                    }
                }
                catch (HttpRequestException) when (!ct.IsCancellationRequested)
                {
                    // Fall through to original "localhost" URL in case the server is IPv6-only.
                }
            }

            using (HttpRequestMessage req = requestFactory(url))
            {
                return await SharedHttp.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            }
        }

        internal static string PreferLoopbackIpv4(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return url;
            if (!string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return url;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            var builder = new UriBuilder(uri) { Host = "127.0.0.1" };
            return builder.Uri.AbsoluteUri;
        }

        protected static void AddIfSet(JObject target, string name, double? value)
        {
            if (value.HasValue) target[name] = value.Value;
        }

        protected static JArray LimitStops(IEnumerable<string> preferred, int max)
        {
            var result = new JArray();
            foreach (string s in preferred)
            {
                if (result.Count >= max) break;
                if (string.IsNullOrEmpty(s) || result.Any(t => (string)t == s)) continue;
                result.Add(s);
            }
            return result;
        }

        protected void ApplyAuth(HttpRequestMessage http)
        {
            switch (Config.Auth)
            {
                case AuthMode.Bearer:
                    if (!string.IsNullOrEmpty(Config.ApiKey))
                        http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiKey);
                    break;
                case AuthMode.Basic:
                    string raw = (Config.Username ?? string.Empty) + ":" + (Config.Password ?? string.Empty);
                    http.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)));
                    break;
                case AuthMode.Header:
                    if (!string.IsNullOrWhiteSpace(Config.AuthHeaderName) && !string.IsNullOrEmpty(Config.ApiKey))
                        http.Headers.TryAddWithoutValidation(Config.AuthHeaderName.Trim(), Config.ApiKey);
                    break;
            }
        }

        private static string DescribeError(HttpResponseMessage resp, string body)
        {
            string detail = ExtractErrorMessage(body);
            string status = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
            return string.IsNullOrEmpty(detail) ? status : status + ": " + detail;
        }

        private static string ExtractErrorMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                JToken root = JToken.Parse(body);
                //gemini's openai-compatible endpoint wraps the error object in an array
                if (root is JArray array) root = array.FirstOrDefault() ?? root;
                if (!(root is JObject)) return Truncate(body.Trim(), 200);
                JToken err = root["error"];
                string msg = err?.Type == JTokenType.Object ? (string)err["message"] : (string)err;
                msg = msg ?? (string)root["message"] ?? (string)root["detail"];
                if (!string.IsNullOrEmpty(msg)) return Truncate(msg, 200);
            }
            catch (JsonReaderException)
            {
            }
            catch (InvalidCastException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (ArgumentException)
            {
            }
            return Truncate(body.Trim(), 200);
        }

        private static string Truncate(string s, int max)
            => s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
