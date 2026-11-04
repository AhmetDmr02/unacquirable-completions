using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    internal sealed class OllamaProvider : HttpProviderBase
    {
        private static readonly ProviderCapabilities s_caps = new ProviderCapabilities { NativeFim = true };

        public OllamaProvider(ProviderConfig config) : base(config) { }

        public override ProviderCapabilities Capabilities => s_caps;

        protected override string ModelsPath => "/api/tags";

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
                ["stream"] = false,
                ["options"] = options,
            };
        }

        protected override string ParseCompletion(JObject body) => (string)body["response"];

        protected override IEnumerable<string> ParseModels(JObject body)
            => (body["models"] as JArray)?.Select(m => (string)m["name"]) ?? Enumerable.Empty<string>();
    }
}
