using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace UnacquirableCompletions
{
    /// <summary>
    /// Top-level VS package. Its main jobs are:
    /// 1. Register the Tools → Options page so users can configure the extension.
    /// 2. Auto-load early so <see cref="Instance"/> is available to MEF components
    ///    (the suggestion session, command filter) by the time the user starts typing.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("Unacquirable Completions", "Inline ghost-text autocomplete from your own model or API.", "2.2.6")]
    [Guid(PackageGuidString)]
    [ProvideOptionPage(typeof(OptionsPage), "Unacquirable Completions", "General", 0, 0, true)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.NoSolution_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class UnacquirableCompletionsPackage : AsyncPackage
    {
        public const string PackageGuidString = "72de11bc-948c-4d3f-94ec-16c022cdcfec";

        public static UnacquirableCompletionsPackage Instance { get; private set; }

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await base.InitializeAsync(cancellationToken, progress);
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Instance = this;

            // Touch the OptionsPage early so LoadSettingsFromStorage runs and the
            // Logger.FileEnabled / OutputPaneEnabled flags are populated before any
            // [Attach] events fire on the very first opened text view.
            var opts = (OptionsPage)GetDialogPage(typeof(OptionsPage));
            if (opts != null && opts.Enabled && ProviderFactory.GetOrCreate(opts) is OllamaProvider ollama)
            {
                ollama.TriggerBackgroundWarmup();
            }

            await ToggleMultilineCommand.InitializeAsync(this);
            await TogglePauseCommand.InitializeAsync(this);
        }

        /// <summary>
        /// Returns the (cached) Tools → Options page. Must be called on the UI thread.
        /// </summary>
        public OptionsPage Options
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return (OptionsPage)GetDialogPage(typeof(OptionsPage));
            }
        }
    }
}
