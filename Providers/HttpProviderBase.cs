using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private static readonly HttpClient s_http = new HttpClient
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

        protected abstract JObject BuildPayload(CompletionRequest request);

        protected abstract string ParseCompletion(JObject body);

        protected abstract IEnumerable<string> ParseModels(JObject body);

        protected virtual bool AcceptCompletion(string completion, CompletionRequest request) => true;

        public async Task<string> CompleteAsync(CompletionRequest request, CancellationToken ct)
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
            using (var http = new HttpRequestMessage(HttpMethod.Post, url))
            {
                http.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                ApplyAuth(http);

                Logger.Log("Http", $"POST {url} kind={Config.Kind} model={Config.Model} maxTokens={request.MaxTokens} timeout={Config.TimeoutSeconds}s");
                var sw = Stopwatch.StartNew();
                try
                {
                    using (var resp = await s_http.SendAsync(http, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false))
                    {
                        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        sw.Stop();
                        Logger.Log("Http", $"{(int)resp.StatusCode} in {sw.ElapsedMilliseconds}ms");

                        if (!resp.IsSuccessStatusCode)
                            throw new ProviderException(DescribeError(resp, body));

                        string raw = ParseCompletion(JObject.Parse(body));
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

        public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(Config.BaseUrl))
                throw new ProviderException("Server URL is not set.");

            string url = Config.Url(ModelsPath);
            using (var http = new HttpRequestMessage(HttpMethod.Get, url))
            {
                ApplyAuth(http);
                Logger.Log("Http", $"GET {url}");
                try
                {
                    using (var resp = await s_http.SendAsync(http, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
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

        private void ApplyAuth(HttpRequestMessage http)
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
