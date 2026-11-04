using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnacquirableCompletions
{
    public partial class OptionsPageControl : UserControl
    {
        private bool _loading;
        private bool _apiKeyDirty;
        private bool _settingApiKey;

        public OptionsPageControl()
        {
            InitializeComponent();
            LogPathTextBox.Text = Logger.LogFilePath;
            PresetComboBox.ItemsSource = ProviderPresets.All;
        }

        private OptionsPage Page => DataContext as OptionsPage;

        internal void LoadFromPage()
        {
            if (Page == null) return;
            _loading = true;
            try
            {
                PasswordBox.Password = CredentialStorage.GetPassword() ?? string.Empty;
                ModelComboBox.ItemsSource = Page.AvailableModels;
                LoadApiKey(Page.ServerUrl);
                StatusText.Text = string.Empty;
            }
            finally
            {
                _loading = false;
            }
            UpdateLayoutForSettings();
            ValidateExtraJson();
        }

        internal void SaveToPage()
        {
            if (Page == null) return;
            CredentialStorage.Save(Page.Username ?? string.Empty, PasswordBox.Password ?? string.Empty);
            if (_apiKeyDirty)
            {
                CredentialStorage.SaveApiKey(Page.ServerUrl, ApiKeyBox.Password);
                _apiKeyDirty = false;
            }
        }

        internal void ShowStatus(string message) => StatusText.Text = message;

        // -------- preset / layout --------

        private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateLayoutForSettings();
            if (_loading || Page == null) return;
            //binding also fires this when the page loads, which must not overwrite saved URLs
            if (!PresetComboBox.IsDropDownOpen && !PresetComboBox.IsKeyboardFocusWithin) return;
            if (!(PresetComboBox.SelectedItem is PresetInfo preset) || preset.Id == ProviderPreset.Custom) return;

            //set the controls, not just the page: their two-way bindings push the values into the page
            //and resetting DataContext from inside this handler left the provider type stale
            Page.AvailableModels = new List<string>();
            ModelComboBox.ItemsSource = Page.AvailableModels;
            ProviderKindComboBox.SelectedItem = preset.Kind;
            ServerUrlTextBox.Text = preset.BaseUrl;
            EndpointPathTextBox.Text = preset.EndpointPath;
            AuthModeComboBox.SelectedItem = preset.Auth;
            FimTemplateComboBox.SelectedItem = preset.FimTemplate;
            ModelComboBox.Text = preset.DefaultModel ?? string.Empty;

            Page.ProviderKind = preset.Kind;
            Page.ServerUrl = preset.BaseUrl;
            Page.EndpointPath = preset.EndpointPath;
            Page.AuthMode = preset.Auth;
            Page.FimTemplate = preset.FimTemplate;
            Page.Model = preset.DefaultModel ?? string.Empty;

            UpdateLayoutForSettings();
            LoadApiKey(Page.ServerUrl);
            StatusText.Text = string.Empty;
        }

        private void OnConnectionShapeChanged(object sender, SelectionChangedEventArgs e) => UpdateLayoutForSettings();

        private void OnServerUrlLostFocus(object sender, RoutedEventArgs e)
        {
            if (!_apiKeyDirty) LoadApiKey(ServerUrlTextBox.Text);
        }

        private void UpdateLayoutForSettings()
        {
            var selectedPreset = PresetComboBox.SelectedItem as PresetInfo;
            PresetHintText.Text = selectedPreset?.Hint ?? string.Empty;

            bool custom = selectedPreset == null || selectedPreset.Id == ProviderPreset.Custom;
            if (!custom && !(ProviderKindComboBox.SelectedItem is ProviderKind current && current == selectedPreset.Kind))
                ProviderKindComboBox.SelectedItem = selectedPreset.Kind;
            ProviderKindComboBox.IsEnabled = custom;

            var auth = AuthModeComboBox.SelectedItem is AuthMode a ? a : AuthMode.None;
            ApiKeyRow.Visibility = auth == AuthMode.Bearer || auth == AuthMode.Header ? Visibility.Visible : Visibility.Collapsed;
            HeaderNameRow.Visibility = auth == AuthMode.Header ? Visibility.Visible : Visibility.Collapsed;
            UsernameRow.Visibility = auth == AuthMode.Basic ? Visibility.Visible : Visibility.Collapsed;
            PasswordRow.Visibility = auth == AuthMode.Basic ? Visibility.Visible : Visibility.Collapsed;

            var kind = ProviderKindComboBox.SelectedItem is ProviderKind k ? k : ProviderKind.Ollama;
            FimTemplateComboBox.IsEnabled = kind == ProviderKind.OpenAiFim;
            FimTemplateHint.Opacity = kind == ProviderKind.OpenAiFim ? 1.0 : 0.5;
        }

        // -------- API key --------

        private void LoadApiKey(string baseUrl)
        {
            _settingApiKey = true;
            try
            {
                ApiKeyBox.Password = CredentialStorage.GetApiKey(baseUrl) ?? string.Empty;
                _apiKeyDirty = false;
            }
            finally
            {
                _settingApiKey = false;
            }
        }

        private void OnApiKeyChanged(object sender, RoutedEventArgs e)
        {
            if (!_settingApiKey) _apiKeyDirty = true;
        }

        // -------- extra JSON --------

        private void OnExtraJsonChanged(object sender, TextChangedEventArgs e) => ValidateExtraJson();

        private void ValidateExtraJson()
        {
            string text = ExtraJsonTextBox.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                ExtraJsonStatus.Text = string.Empty;
                return;
            }
            JsonMerge.TryParseObject(text, out string error);
            ExtraJsonStatus.Text = error == null ? "Valid JSON object." : "Invalid: " + error;
            ExtraJsonStatus.Foreground = error == null ? Brushes.Gray : Brushes.IndianRed;
        }

        // -------- refresh / test --------

        private ICompletionProvider BuildLiveProvider()
        {
            ProviderConfig config = ProviderFactory.FromOptions(
                Page,
                apiKeyOverride: ApiKeyBox.Password,
                usernameOverride: UsernameTextBox.Text,
                passwordOverride: PasswordBox.Password);
            return ProviderFactory.Create(config);
        }

        private async void OnRefreshModelsClicked(object sender, RoutedEventArgs e)
        {
            if (Page == null) return;
            RefreshButton.IsEnabled = false;
            StatusText.Text = "Refreshing…";
            try
            {
                IReadOnlyList<string> models = await BuildLiveProvider().ListModelsAsync(CancellationToken.None);
                Page.AvailableModels = new List<string>(models);
                ModelComboBox.ItemsSource = Page.AvailableModels;
                StatusText.Text = $"Found {models.Count} model(s).";
            }
            catch (Exception ex)
            {
                Logger.LogException("Options", ex);
                StatusText.Text = $"Refresh failed: {ex.Message}";
            }
            finally
            {
                RefreshButton.IsEnabled = true;
            }
        }

        private async void OnTestConnectionClicked(object sender, RoutedEventArgs e)
        {
            if (Page == null) return;
            TestButton.IsEnabled = false;
            StatusText.Text = "Sending a test completion…";
            var sw = Stopwatch.StartNew();
            try
            {
                var request = new CompletionRequest
                {
                    Prefix = "// File: test.cs\nint Add(int a, int b)\n{\n    return ",
                    Suffix = "\n}\n",
                    SingleLine = true,
                    MaxTokens = 16,
                    Stop = new[] { "\n" },
                    Temperature = Page.SendTemperature ? Page.Temperature : (double?)null,
                    TopP = Page.SendTopP ? Page.TopP : (double?)null,
                };
                string completion = await BuildLiveProvider().CompleteAsync(request, CancellationToken.None);
                sw.Stop();

                StatusText.Text = string.IsNullOrWhiteSpace(completion)
                    ? $"Connected ({sw.ElapsedMilliseconds} ms), but the model returned nothing or timed out."
                    : $"OK ({sw.ElapsedMilliseconds} ms). Model suggested: {completion.Trim()}";
            }
            catch (Exception ex)
            {
                Logger.LogException("Options", ex);
                StatusText.Text = $"Failed: {ex.Message}";
            }
            finally
            {
                TestButton.IsEnabled = true;
            }
        }

        // -------- open log --------

        private void OnOpenLogClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = Logger.LogFilePath;
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                else
                    StatusText.Text = $"Log file not yet created: {path}";
            }
            catch (Exception ex)
            {
                Logger.LogException("Options", ex);
                StatusText.Text = $"Open failed: {ex.Message}";
            }
        }
    }
}
