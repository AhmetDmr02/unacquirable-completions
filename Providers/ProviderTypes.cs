using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UnacquirableCompletions
{
    public enum ProviderKind { Ollama, OpenAiFim, OpenAiChat }

    public enum AuthMode { None, Bearer, Basic, Header }

    public enum FimTemplate { None, Qwen, DeepSeek, CodeLlama, StarCoder }

    internal interface ICompletionProvider
    {
        ProviderCapabilities Capabilities { get; }
        Task<string> CompleteAsync(CompletionRequest request, CancellationToken ct);
        Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct);
    }

    internal sealed class CompletionRequest
    {
        public string Prefix { get; set; } = string.Empty;
        public string Suffix { get; set; } = string.Empty;
        public bool SingleLine { get; set; }
        public int MaxLines { get; set; } = int.MaxValue;
        public bool AllowLeadingNewline { get; set; }
        public int MaxTokens { get; set; } = 128;
        public IReadOnlyList<string> Stop { get; set; } = Array.Empty<string>();
        public double? Temperature { get; set; }
        public double? TopP { get; set; }
    }

    internal sealed class ProviderCapabilities
    {
        public bool NativeFim { get; set; }
        public int MaxStopSequences { get; set; } = int.MaxValue;
    }

    internal sealed class ProviderConfig
    {
        public ProviderKind Kind { get; set; }
        public string BaseUrl { get; set; } = string.Empty;
        public string EndpointPath { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public AuthMode Auth { get; set; }
        public string AuthHeaderName { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public FimTemplate FimTemplate { get; set; }
        public string ExtraRequestJson { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = 30;

        public string Url(string path)
        {
            string b = (BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            string p = (path ?? string.Empty).Trim();
            if (p.Length == 0) return b;
            return b + (p.StartsWith("/") ? p : "/" + p);
        }
    }

    internal sealed class ProviderException : Exception
    {
        public ProviderException(string message) : base(message) { }
    }
}
