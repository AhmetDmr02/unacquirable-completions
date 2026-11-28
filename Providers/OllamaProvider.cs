using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    internal sealed class OllamaProvider : HttpProviderBase
    {
        private const string DefaultKeepAlive = "30m";
        private static readonly ProviderCapabilities s_caps = new ProviderCapabilities { NativeFim = true };

        private int _warmupStarted;

        public OllamaProvider(ProviderConfig config) : base(config) { }

        public override ProviderCapabilities Capabilities => s_caps;

        protected override string ModelsPath => "/api/tags";

        public override Task<string> CompleteAsync(CompletionRequest request, CancellationToken ct)
        {
            TriggerBackgroundWarmup();
            return base.CompleteAsync(request, ct);
        }

        internal void TriggerBackgroundWarmup()
        {
            if (Interlocked.CompareExchange(ref _warmupStarted, 1, 0) == 0)
                _ = EnsureModelWarmAsync();
        }

        protected override JObject BuildPayload(CompletionRequest request)
        {
            var stops = new JArray(FimText.OllamaStops.Concat(request.Stop ?? Enumerable.Empty<string>()).Distinct().ToArray());

            var options = new JObject
            {
                ["num_predict"] = request.MaxTokens,
                ["stop"] = stops,
            };
            AddIfSet(options, "temperature", request.Temperature);
            AddIfSet(options, "top_p", request.TopP);

            return new JObject
            {
                ["model"] = Config.Model,
                ["prompt"] = request.Prefix ?? string.Empty,
                ["suffix"] = request.Suffix ?? string.Empty,
                ["stream"] = true,
                ["keep_alive"] = DefaultKeepAlive,
                ["options"] = options,
            };
        }

        protected override bool IsStreamingResponse(HttpResponseMessage resp)
        {
            string mediaType = resp?.Content?.Headers?.ContentType?.MediaType;
            return string.Equals(mediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase);
        }

        protected override bool TryParseStreamLine(string line, out string delta, out bool done)
        {
            delta = null;
            done = false;
            if (string.IsNullOrWhiteSpace(line)) return false;

            JObject obj = JObject.Parse(line);
            if (obj["error"] != null)
                throw new ProviderException((string)obj["error"]);

            delta = (string)obj["response"];
            done = (bool?)obj["done"] == true;
            return true;
        }

        protected override string ParseCompletion(JObject body) => (string)body["response"];

        protected override IEnumerable<string> ParseModels(JObject body)
            => (body["models"] as JArray)?.Select(m => (string)m["name"]) ?? Enumerable.Empty<string>();

        /// <summary>
        /// Sends a one-shot, non-cancellable empty-prompt preload request so that typing
        /// during an initial cold start never closes the last waiting client connection and
        /// causes Ollama to abort llama-server loading mid-way.
        /// </summary>
        private async Task EnsureModelWarmAsync()
        {
            if (string.IsNullOrWhiteSpace(Config.BaseUrl) || string.IsNullOrWhiteSpace(Config.Model))
                return;

            try
            {
                var preload = new JObject
                {
                    ["model"] = Config.Model,
                    ["keep_alive"] = DefaultKeepAlive,
                };
                string url = Config.Url(Config.EndpointPath);
                string payloadJson = preload.ToString(Formatting.None);
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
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
                    HttpCompletionOption.ResponseContentRead,
                    cts.Token).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                        Interlocked.Exchange(ref _warmupStarted, 0);
                }
            }
            catch
            {
                // Server may not be up yet; allow a future request to retry warmup.
                Interlocked.Exchange(ref _warmupStarted, 0);
            }
        }
    }
}
