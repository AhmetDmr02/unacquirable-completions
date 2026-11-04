using System;
using System.ComponentModel.Design;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Task = System.Threading.Tasks.Task;

namespace UnacquirableCompletions
{
    internal static class ToggleMultilineCommand
    {
        public static readonly Guid CommandSet = new Guid("3c5f8a2e-6b1d-4e7a-9f20-8d4b1c7e5a93");
        public const int CommandId = 0x0100;

        private static MultilineMode s_modeBeforeAlways = MultilineMode.Auto;

        public static async Task InitializeAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!(await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)) return;

            var command = new OleMenuCommand((s, e) => Execute(package), new CommandID(CommandSet, CommandId));
            command.BeforeQueryStatus += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                command.Checked = UnacquirableCompletionsPackage.Instance?.Options.MultilineMode == MultilineMode.Always;
            };
            commands.AddCommand(command);
        }

        private static void Execute(AsyncPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            OptionsPage options = UnacquirableCompletionsPackage.Instance?.Options;
            if (options == null) return;

            if (options.MultilineMode == MultilineMode.Always)
            {
                options.MultilineMode = s_modeBeforeAlways;
            }
            else
            {
                s_modeBeforeAlways = options.MultilineMode;
                options.MultilineMode = MultilineMode.Always;
            }
            options.SaveSettingsToStorage();

            string status = options.MultilineMode == MultilineMode.Always
                ? "Unacquirable Completions: multi-line ON"
                : $"Unacquirable Completions: multi-line {options.MultilineMode}";
            Logger.Log("Command", "multi-line mode -> " + options.MultilineMode);
            _ = StatusBar.SetAsync(status);

            IWpfTextView view = GetActiveView(package);
            if (view != null && ViewFilter.ShouldAttach(view, "ToggleMultiline"))
                SuggestionSession.GetOrCreate(view).RequestNow(status);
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
