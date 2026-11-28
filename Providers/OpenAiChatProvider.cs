using System;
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

        protected override bool IsChatProvider => true;

        //no stop sequences: a reply that opens with a code fence would stop at its first newline;
        //streaming early-stop handles single-line and fenced replies without premature cutoff
        protected override JObject BuildPayload(CompletionRequest request)
        {
            var payload = new JObject
            {
                ["model"] = Config.Model,
                ["max_tokens"] = request.MaxTokens,
                ["stream"] = true,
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

        protected override bool TryParseStreamLine(string line, out string delta, out bool done)
        {
            delta = null;
            done = false;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) return false;

            string data = line.Substring(5).TrimStart();
            if (data.Length == 0) return false;
            if (data == "[DONE]")
            {
                done = true;
                return true;
            }

            JObject body = JObject.Parse(data);
            JToken choice = (body["choices"] as JArray)?.FirstOrDefault();
            if (choice == null) return true;

            delta = (string)choice["delta"]?["content"] ?? (string)choice["message"]?["content"];
            JToken finish = choice["finish_reason"];
            done = finish != null && finish.Type != JTokenType.Null;
            return true;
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
