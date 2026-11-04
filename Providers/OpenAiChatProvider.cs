using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    internal sealed class OpenAiChatProvider : HttpProviderBase
    {
        private static readonly ProviderCapabilities s_caps = new ProviderCapabilities
        {
            NativeFim = false,
            MaxStopSequences = 4,
        };

        public OpenAiChatProvider(ProviderConfig config) : base(config) { }

        public override ProviderCapabilities Capabilities => s_caps;

        protected override string ModelsPath => "/models";

        //no stop sequences: a reply that opens with a code fence would stop at its first newline
        protected override JObject BuildPayload(CompletionRequest request)
        {
            var payload = new JObject
            {
                ["model"] = Config.Model,
                ["max_tokens"] = request.MaxTokens,
                ["stream"] = false,
                ["messages"] = new JArray
                {
                    new JObject { ["role"] = "system", ["content"] = ChatPrompt.SystemMessage },
                    new JObject
                    {
                        ["role"] = "user",
                        ["content"] = ChatPrompt.BuildUserMessage(request.Prefix, request.Suffix, request.SingleLine),
                    },
                },
            };
            AddIfSet(payload, "temperature", request.Temperature);
            AddIfSet(payload, "top_p", request.TopP);
            return payload;
        }

        protected override string ParseCompletion(JObject body)
        {
            JToken choice = (body["choices"] as JArray)?.FirstOrDefault();
            return ChatPrompt.CleanReply((string)choice?["message"]?["content"]);
        }

        protected override bool AcceptCompletion(string completion, CompletionRequest request)
        {
            if (!ChatPrompt.RepeatsFollowingCode(completion, request.Suffix)) return true;
            Logger.Log("Http", "reply dropped: it repeats code after the cursor");
            return false;
        }

        protected override IEnumerable<string> ParseModels(JObject body)
            => (body["data"] as JArray)?.Select(m => (string)m["id"]) ?? Enumerable.Empty<string>();
    }
}
