using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.VisualStudio.Shell;
using CancelEventArgs = System.ComponentModel.CancelEventArgs;

namespace UnacquirableCompletions
{
    /// <summary>
    /// Tools → Options → Unacquirable Completions → General.
    ///
    /// Backed by a custom WPF UI (<see cref="OptionsPageControl"/>). All persisted
    /// properties keep their original names, defaults, and attributes — VS persists
    /// them by reflection regardless of how they're rendered, and the [Category] /
    /// [DisplayName] / [Description] metadata is still honored by Tools → Import
    /// and Export Settings.
    ///
    /// <see cref="Username"/> and <see cref="Password"/> still round-trip through
    /// <see cref="CredentialStorage"/>; the password specifically is loaded into
    /// the unbound <see cref="OptionsPageControl.PasswordBox"/> on activate and
    /// saved back on apply (see <see cref="OptionsPageControl"/>).
    /// </summary>
    public enum MultilineMode { Auto, Always, Never }

    [Guid("b179110f-fff4-40cd-8824-858db36e4bf8")]
    [ComVisible(true)]
    public class OptionsPage : UIElementDialogPage
    {
        private const string CategoryConnection = "Connection";
        private const string CategoryAuthentication = "Authentication";
        private const string CategoryGeneration = "Generation";
        private const string CategoryAdvanced = "Advanced";
        private const string CategoryBehavior = "Behavior";
        private const string PasswordSentinel = "********";

        // --- Connection ---

        [Category(CategoryConnection)]
        [DisplayName("Preset")]
        [Description("Fills in provider type, URLs and authentication for a known service. Custom leaves them as set.")]
        public ProviderPreset Preset { get; set; } = ProviderPreset.Ollama;

        [Category(CategoryConnection)]
        [DisplayName("Provider type")]
        [Description("Ollama: native /api/generate. OpenAiFim: OpenAI-style completions with prompt + suffix. OpenAiChat: OpenAI-style chat completions. Set by the preset; choose the Custom preset to change it.")]
        public ProviderKind ProviderKind { get; set; } = ProviderKind.Ollama;

        [Category(CategoryConnection)]
        [DisplayName("Server URL")]
        [Description("Base URL of the API, e.g. http://localhost:11434 or https://api.openai.com/v1.")]
        public string ServerUrl { get; set; } = "http://localhost:11434";

        [Category(CategoryConnection)]
        [DisplayName("Endpoint path")]
        [Description("Path appended to the server URL for completion requests, e.g. /api/generate or /chat/completions.")]
        public string EndpointPath { get; set; } = "/api/generate";

        [Category(CategoryConnection)]
        [DisplayName("Model")]
        [Description("Model name, e.g. qwen2.5-coder:1.5b or codestral-latest.")]
        public string Model { get; set; } = "qwen2.5-coder:1.5b";

        // --- Authentication ---

        [Category(CategoryAuthentication)]
        [DisplayName("Authentication")]
        [Description("None, Bearer API key, HTTP Basic, or an API key in a custom header. Secrets are stored in the Windows Credential Manager.")]
        public AuthMode AuthMode { get; set; } = AuthMode.None;

        [Category(CategoryAuthentication)]
        [DisplayName("API key header name")]
        [Description("Header that carries the API key when Authentication is Header, e.g. x-api-key or api-key.")]
        public string AuthHeaderName { get; set; } = "x-api-key";

        [Browsable(false)]
        public bool UseAuthentication { get; set; } = false;

        [Browsable(false)]
        public int SettingsVersion { get; set; } = 0;

        [Category(CategoryAuthentication)]
        [DisplayName("Username")]
        [Description("HTTP Basic auth username. Stored alongside the password in the Windows Credential Manager.")]
        public string Username
        {
            get => CredentialStorage.GetUsername() ?? string.Empty;
            set => CredentialStorage.Save(value ?? string.Empty, CredentialStorage.GetPassword() ?? string.Empty);
        }

        [Category(CategoryAuthentication)]
        [DisplayName("Password")]
        [Description("HTTP Basic auth password. Stored securely in the Windows Credential Manager (target: UnacquirableCompletions:Auth).")]
        [PasswordPropertyText(true)]
        public string Password
        {
            // Show a sentinel rather than the real password so it never leaves the credential store
            // (Import/Export Settings reads property values; we don't want the cleartext leaked).
            get => string.IsNullOrEmpty(CredentialStorage.GetPassword()) ? string.Empty : PasswordSentinel;
            set
            {
                if (value == PasswordSentinel) return;       // unchanged in the dialog
                CredentialStorage.Save(CredentialStorage.GetUsername() ?? string.Empty, value ?? string.Empty);
            }
        }

        // --- Behavior ---

        [Category(CategoryBehavior)]
        [DisplayName("Enabled")]
        [Description("Globally enable or disable inline suggestions.")]
        public bool Enabled { get; set; } = true;

        [Category(CategoryBehavior)]
        [DisplayName("Debounce delay (ms)")]
        [Description("Idle time after the last keystroke before requesting a suggestion. Default: 300 ms.")]
        public int DebounceMs { get; set; } = 300;

        [Category(CategoryBehavior)]
        [DisplayName("Esc cooldown (ms)")]
        [Description("Quiet period after pressing Esc on a suggestion before automatic suggestions trigger again. Set to 0 to disable. Default: 2000 ms.")]
        public int EscCooldownMs { get; set; } = 2000;

        [Category(CategoryBehavior)]
        [DisplayName("Max prefix characters")]
        [Description("Maximum number of characters before the cursor sent as context.")]
        public int MaxPrefixChars { get; set; } = 4096;

        [Category(CategoryBehavior)]
        [DisplayName("Max suffix characters")]
        [Description("Maximum number of characters after the cursor sent as context.")]
        public int MaxSuffixChars { get; set; } = 1024;

        [Category(CategoryBehavior)]
        [DisplayName("Include related C# types")]
        [Description("C# only: also send the members of types used near the cursor that are declared elsewhere (other files, or far away in this one), so the model knows which fields and methods exist.")]
        public bool IncludeRelatedTypes { get; set; } = true;

        [Category(CategoryBehavior)]
        [DisplayName("Max related-types characters")]
        [Description("Upper limit for the related-types text added to each request. Closest types are kept first. Default: 3000.")]
        public int MaxRelatedChars { get; set; } = 3000;

        [Category(CategoryGeneration)]
        [DisplayName("Send temperature")]
        [Description("Untick for models that reject a temperature parameter (some reasoning models).")]
        public bool SendTemperature { get; set; } = true;

        [Category(CategoryGeneration)]
        [DisplayName("Temperature")]
        [Description("Sampling temperature. Low values give more predictable completions. Default 0.2.")]
        public double Temperature { get; set; } = 0.2;

        [Category(CategoryGeneration)]
        [DisplayName("Send top_p")]
        [Description("Untick for models that reject a top_p parameter.")]
        public bool SendTopP { get; set; } = true;

        [Category(CategoryGeneration)]
        [DisplayName("top_p")]
        [Description("Nucleus sampling cutoff. Default 0.95.")]
        public double TopP { get; set; } = 0.95;

        // --- Advanced ---

        [Category(CategoryAdvanced)]
        [DisplayName("FIM template")]
        [Description("OpenAiFim only. None sends prompt + suffix and lets the server apply FIM tokens. Otherwise the prompt is wrapped in the chosen model family's FIM tokens.")]
        public FimTemplate FimTemplate { get; set; } = FimTemplate.None;

        [Category(CategoryAdvanced)]
        [DisplayName("Extra request JSON")]
        [Description("JSON object merged into every completion request body, e.g. {\"options\": {\"num_ctx\": 8192}}. A null value removes a field.")]
        public string ExtraRequestJson { get; set; } = string.Empty;

        [Category(CategoryBehavior)]
        [DisplayName("Max tokens (single-line)")]
        [Description("Upper bound on tokens to generate for a single-line suggestion. Default 64.")]
        public int MaxPredictSingleLine { get; set; } = 64;

        [Category(CategoryBehavior)]
        [DisplayName("Max tokens (multi-line)")]
        [Description("Upper bound on tokens to generate for a multi-line suggestion. Default 256.")]
        public int MaxPredictMultiLine { get; set; } = 256;

        [Category(CategoryBehavior)]
        [DisplayName("Request timeout (seconds)")]
        [Description("HTTP timeout for each completion request.")]
        public int TimeoutSeconds { get; set; } = 30;

        [Category(CategoryBehavior)]
        [DisplayName("Multi-line completions")]
        [Description("Auto: allow multi-line in code contexts, single-line in comments/strings. Always: never restrict. Never: always single-line.")]
        public MultilineMode MultilineMode { get; set; } = MultilineMode.Auto;

        [Category(CategoryBehavior)]
        [DisplayName("Max completion lines")]
        [Description("Hard ceiling on the number of lines a single completion can produce, applied after all other filters. Default 12.")]
        public int MaxCompletionLines { get; set; } = 12;

        // --- Diagnostics ---
        // Backing fields hold the persisted state; setters mirror to Logger so it
        // never has to reach into Options on the hot path. OnActivate / OnApply
        // re-push as belt-and-braces in case persistence ever bypasses the setter.

        private bool _logToFile = false;
        [Category(CategoryBehavior)]
        [DisplayName("Log to file")]
        [Description("Write diagnostic events to %TEMP%\\UnacquirableCompletions.log. Useful for bug reports.")]
        public bool LogToFile
        {
            get => _logToFile;
            set
            {
                _logToFile = value;
                Logger.FileEnabled = value;
            }
        }

        private bool _logToOutputPane = false;
        [Category(CategoryBehavior)]
        [DisplayName("Log to Output pane")]
        [Description("Show diagnostic events in a dedicated 'Unacquirable Completions' pane in the Output window. Useful for live debugging.")]
        public bool LogToOutputPane
        {
            get => _logToOutputPane;
            set
            {
                _logToOutputPane = value;
                Logger.OutputPaneEnabled = value;
            }
        }

        // --- Runtime-only state for the WPF UI ---
        // Populated by the "Refresh" button. Hidden from the property grid AND
        // from Import/Export Settings so a transient list of model names doesn't
        // get persisted to user settings XML.

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public List<string> AvailableModels { get; set; } = new List<string>();

        // --- WPF host plumbing ---

        private OptionsPageControl _control;

        protected override UIElement Child
        {
            get
            {
                if (_control == null) _control = new OptionsPageControl();
                return _control;
            }
        }

        protected override void OnActivate(CancelEventArgs e)
        {
            base.OnActivate(e);
            Logger.FileEnabled = _logToFile;
            Logger.OutputPaneEnabled = _logToOutputPane;

            // Bind the WPF control's DataContext to this page so XAML bindings
            // resolve, then explicitly re-load fields that bindings can't reach
            // (the password). Re-loading every activation is necessary because
            // re-opening the dialog reuses the same control instance, so a
            // DataContextChanged handler wouldn't fire.
            var c = (OptionsPageControl)Child;
            c.DataContext = this;
            c.LoadFromPage();
        }

        protected override void OnApply(PageApplyEventArgs e)
        {
            JsonMerge.TryParseObject(ExtraRequestJson, out string jsonError);
            if (jsonError != null)
            {
                e.ApplyBehavior = ApplyKind.CancelNoNavigate;
                ((OptionsPageControl)Child).ShowStatus("Extra request JSON is invalid: " + jsonError);
                return;
            }

            Logger.FileEnabled = _logToFile;
            Logger.OutputPaneEnabled = _logToOutputPane;

            // Persist the unbound PasswordBox via CredentialStorage. Username
            // already flows through normal data binding + its own setter.
            ((OptionsPageControl)Child).SaveToPage();

            base.OnApply(e);
            ProviderFactory.Invalidate();
        }

        public override void LoadSettingsFromStorage()
        {
            base.LoadSettingsFromStorage();

            //settings saved before auth modes existed only had this flag
            if (UseAuthentication && AuthMode == AuthMode.None)
                AuthMode = AuthMode.Basic;
            UseAuthentication = false;

            // One-time migration from the old 1000ms default so existing installs
            // immediately get responsive completions while respecting future edits.
            if (SettingsVersion < 1)
            {
                if (DebounceMs == 1000)
                    DebounceMs = 300;
                SettingsVersion = 1;
                try { SaveSettingsToStorage(); } catch { }
            }

            ProviderFactory.Invalidate();
        }
    }
}
