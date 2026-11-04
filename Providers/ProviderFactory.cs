using System;

namespace UnacquirableCompletions
{
    internal static class ProviderFactory
    {
        private static readonly object s_lock = new object();
        private static ICompletionProvider s_current;

        public static ICompletionProvider GetOrCreate(OptionsPage options)
        {
            lock (s_lock)
            {
                if (s_current == null)
                {
                    ProviderConfig config = FromOptions(options);
                    s_current = Create(config);
                    Logger.Log("Provider", $"created {config.Kind} for {config.Url(config.EndpointPath)} model={config.Model} auth={config.Auth}");
                }
                return s_current;
            }
        }

        public static void Invalidate()
        {
            lock (s_lock) s_current = null;
        }

        public static ICompletionProvider Create(ProviderConfig config)
        {
            switch (config.Kind)
            {
                case ProviderKind.Ollama: return new OllamaProvider(config);
                case ProviderKind.OpenAiFim: return new OpenAiFimProvider(config);
                case ProviderKind.OpenAiChat: return new OpenAiChatProvider(config);
                default: throw new ArgumentOutOfRangeException(nameof(config), config.Kind, "Unknown provider kind");
            }
        }

        public static ProviderConfig FromOptions(OptionsPage o, string apiKeyOverride = null, string usernameOverride = null, string passwordOverride = null)
        {
            var config = new ProviderConfig
            {
                Kind = EffectiveKind(o),
                BaseUrl = o.ServerUrl ?? string.Empty,
                EndpointPath = o.EndpointPath ?? string.Empty,
                Model = o.Model ?? string.Empty,
                Auth = o.AuthMode,
                AuthHeaderName = o.AuthHeaderName ?? string.Empty,
                FimTemplate = o.FimTemplate,
                ExtraRequestJson = o.ExtraRequestJson ?? string.Empty,
                TimeoutSeconds = o.TimeoutSeconds,
            };

            if (config.Auth == AuthMode.Bearer || config.Auth == AuthMode.Header)
                config.ApiKey = apiKeyOverride ?? CredentialStorage.GetApiKey(config.BaseUrl) ?? string.Empty;

            if (config.Auth == AuthMode.Basic)
            {
                if (usernameOverride != null || passwordOverride != null)
                {
                    config.Username = usernameOverride ?? string.Empty;
                    config.Password = passwordOverride ?? string.Empty;
                }
                else
                {
                    var creds = CredentialStorage.Read();
                    config.Username = creds.Username ?? string.Empty;
                    config.Password = creds.Password ?? string.Empty;
                }
            }

            return config;
        }

        public static string Identity(OptionsPage o)
            => $"{EffectiveKind(o)}|{o.ServerUrl}|{o.EndpointPath}|{o.Model}|{o.FimTemplate}";

        //a preset fixes the protocol so a stale provider type can never send the wrong request shape
        public static ProviderKind EffectiveKind(OptionsPage o)
        {
            PresetInfo preset = o.Preset == ProviderPreset.Custom ? null : ProviderPresets.Get(o.Preset);
            return preset?.Kind ?? o.ProviderKind;
        }
    }
}
