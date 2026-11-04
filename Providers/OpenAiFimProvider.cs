using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    internal sealed class OpenAiFimProvider : HttpProviderBase
    {
        private static readonly ProviderCapabilities s_caps = new ProviderCapabilities
        {
            NativeFim = true,
            MaxStopSequences = 4,
        };

        public OpenAiFimProvider(ProviderConfig config) : base(config) { }

        public override ProviderCapabilities Capabilities => s_caps;

        protected override string ModelsPath => "/models";

        protected override JObject BuildPayload(CompletionRequest request)
        {
            var payload = new JObject
            {
                ["model"] = Config.Model,
                ["max_tokens"] = request.MaxTokens,
                ["stream"] = false,
            };

            if (Config.FimTemplate == FimTemplate.None)
            {
                payload["prompt"] = request.Prefix ?? string.Empty;
                payload["suffix"] = request.Suffix ?? string.Empty;
            }
            else
            {
                payload["prompt"] = FimText.BuildPrompt(Config.FimTemplate, request.Prefix, request.Suffix);
            }

            var preferredStops = (request.Stop ?? Enumerable.Empty<string>()).ToList();
            string end = FimText.EndToken(Config.FimTemplate);
            if (end != null) preferredStops.Add(end);
            JArray stops = LimitStops(preferredStops, Capabilities.MaxStopSequences);
            if (stops.Count > 0) payload["stop"] = stops;

            AddIfSet(payload, "temperature", request.Temperature);
            AddIfSet(payload, "top_p", request.TopP);
            return payload;
        }

        //plain completions return choices[].text, Mistral's FIM endpoint returns a chat-style message
        protected override string ParseCompletion(JObject body)
        {
            JToken choice = (body["choices"] as JArray)?.FirstOrDefault();
            if (choice == null) return null;
            return (string)choice["text"] ?? (string)choice["message"]?["content"];
        }

        protected override IEnumerable<string> ParseModels(JObject body)
            => (body["data"] as JArray)?.Select(m => (string)m["id"]) ?? Enumerable.Empty<string>();
    }
}
