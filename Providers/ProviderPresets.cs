using System.Collections.Generic;
using System.Linq;

namespace UnacquirableCompletions
{
    public enum ProviderPreset { Custom, Ollama, Mistral, DeepSeek, LocalOpenAiServer, OpenAI, Grok, Gemini, OpenRouter }

    internal sealed class PresetInfo
    {
        public ProviderPreset Id { get; set; }
        public string DisplayName { get; set; }
        public ProviderKind Kind { get; set; }
        public string BaseUrl { get; set; }
        public string EndpointPath { get; set; }
        public AuthMode Auth { get; set; }
        public string DefaultModel { get; set; } = string.Empty;
        public FimTemplate FimTemplate { get; set; }
        public string Hint { get; set; } = string.Empty;
    }

    internal static class ProviderPresets
    {
        private const string ChatHint =
            "Chat API: the gap at the cursor is described in a prompt instead of sent as prefix + suffix, so suggestions are less precise than a FIM model's. " +
            "Use a fast model (Flash, mini, Lite) and turn thinking/reasoning off if it has it. " +
            "If requests fail, try unticking \"Send temperature\" and \"Send top_p\".";

        public static IReadOnlyList<PresetInfo> All { get; } = new[]
        {
            new PresetInfo
            {
                Id = ProviderPreset.Ollama, DisplayName = "Ollama",
                Kind = ProviderKind.Ollama, BaseUrl = "http://localhost:11434", EndpointPath = "/api/generate",
                Auth = AuthMode.None, DefaultModel = "qwen2.5-coder:1.5b",
                Hint = "Use a base or code model with FIM support (qwen2.5-coder, deepseek-coder, codellama:code).",
            },
            new PresetInfo
            {
                Id = ProviderPreset.Mistral, DisplayName = "Mistral Codestral (FIM)",
                Kind = ProviderKind.OpenAiFim, BaseUrl = "https://api.mistral.ai/v1", EndpointPath = "/fim/completions",
                Auth = AuthMode.Bearer, DefaultModel = "codestral-latest",
                Hint = "Keys from the dedicated Codestral console use https://codestral.mistral.ai/v1 instead.",
            },
            new PresetInfo
            {
                Id = ProviderPreset.DeepSeek, DisplayName = "DeepSeek (FIM)",
                Kind = ProviderKind.OpenAiFim, BaseUrl = "https://api.deepseek.com/beta", EndpointPath = "/completions",
                Auth = AuthMode.Bearer, DefaultModel = "deepseek-chat",
                Hint = "Uses DeepSeek's beta FIM completion endpoint (prompt + suffix).",
            },
            new PresetInfo
            {
                Id = ProviderPreset.LocalOpenAiServer, DisplayName = "Local server (LM Studio, llama.cpp, vLLM)",
                Kind = ProviderKind.OpenAiFim, BaseUrl = "http://localhost:1234/v1", EndpointPath = "/completions",
                Auth = AuthMode.None, FimTemplate = FimTemplate.Qwen,
                Hint = "Pick the FIM template that matches your model under Advanced. LM Studio defaults to port 1234, llama.cpp to 8080, vLLM to 8000.",
            },
            new PresetInfo
            {
                Id = ProviderPreset.OpenAI, DisplayName = "OpenAI (chat)",
                Kind = ProviderKind.OpenAiChat, BaseUrl = "https://api.openai.com/v1", EndpointPath = "/chat/completions",
                Auth = AuthMode.Bearer, Hint = ChatHint,
            },
            new PresetInfo
            {
                Id = ProviderPreset.Grok, DisplayName = "xAI Grok (chat)",
                Kind = ProviderKind.OpenAiChat, BaseUrl = "https://api.x.ai/v1", EndpointPath = "/chat/completions",
                Auth = AuthMode.Bearer, Hint = ChatHint,
            },
            new PresetInfo
            {
                Id = ProviderPreset.Gemini, DisplayName = "Google Gemini (chat)",
                Kind = ProviderKind.OpenAiChat, BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai", EndpointPath = "/chat/completions",
                Auth = AuthMode.Bearer, Hint = ChatHint,
            },
            new PresetInfo
            {
                Id = ProviderPreset.OpenRouter, DisplayName = "OpenRouter (chat)",
                Kind = ProviderKind.OpenAiChat, BaseUrl = "https://openrouter.ai/api/v1", EndpointPath = "/chat/completions",
                Auth = AuthMode.Bearer, Hint = ChatHint,
            },
            new PresetInfo
            {
                Id = ProviderPreset.Custom, DisplayName = "Custom",
                Hint = "Set the provider type, URLs and authentication yourself.",
            },
        };

        public static PresetInfo Get(ProviderPreset id) => All.FirstOrDefault(p => p.Id == id);
    }
}
