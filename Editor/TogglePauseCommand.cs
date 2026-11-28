using System;
using System.ComponentModel.Design;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Task = System.Threading.Tasks.Task;

namespace UnacquirableCompletions
{
    /// <summary>
    /// Alt+Shift+M command ("Pause / Resume Completions") for temporarily silencing
    /// inline suggestions during manual editing without altering persisted settings.
    /// </summary>
    internal static class TogglePauseCommand
    {
        public const int CommandId = 0x0101;

        public static async Task InitializeAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!(await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)) return;

            var command = new OleMenuCommand((s, e) => Execute(package), new CommandID(ToggleMultilineCommand.CommandSet, CommandId));
            command.BeforeQueryStatus += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                command.Text = SuggestionSession.IsTemporarilyPaused
                    ? "Resume Completions (Paused)"
                    : "Pause Completions";
            };
            commands.AddCommand(command);
        }

        private static void Execute(AsyncPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bool nowPaused = !SuggestionSession.IsTemporarilyPaused;
            SuggestionSession.IsTemporarilyPaused = nowPaused;

            string status = nowPaused
                ? "Unacquirable Completions: paused (Alt+Shift+M to resume)"
                : "Unacquirable Completions: resumed";
            Logger.Log("Command", nowPaused ? "completions paused" : "completions resumed");
            _ = StatusBar.SetAsync(status);

            IWpfTextView view = GetActiveView(package);
            if (view != null && ViewFilter.ShouldAttach(view, "TogglePause"))
            {
                SuggestionSession session = SuggestionSession.GetOrCreate(view);
                if (nowPaused)
                    session.CancelAndDismiss("temporarily paused");
                else
                    session.RequestNow(status);
            }
        }

        private static IWpfTextView GetActiveView(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(services.GetService(typeof(SVsTextManager)) is IVsTextManager textManager)) return null;
            if (textManager.GetActiveView(1, null, out IVsTextView active) != 0 || active == null) return null;
            var model = services.GetService(typeof(SComponentModel)) as IComponentModel;
            return model?.GetService<IVsEditorAdaptersFactoryService>()?.GetWpfTextView(active);
        }
    }
}
