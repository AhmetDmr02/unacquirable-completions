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

        public static async Task InitializeAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!(await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)) return;

            var command = new OleMenuCommand((s, e) => Execute(package), new CommandID(CommandSet, CommandId));
            command.BeforeQueryStatus += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                MultilineMode? mode = UnacquirableCompletionsPackage.Instance?.Options.MultilineMode;
                command.Text = mode == null ? "Cycle Multi-line Completions" : "Multi-line Completions: " + Label(mode.Value);
            };
            commands.AddCommand(command);
        }

        private static MultilineMode Next(MultilineMode mode)
        {
            switch (mode)
            {
                case MultilineMode.Auto: return MultilineMode.Never;
                case MultilineMode.Never: return MultilineMode.Always;
                default: return MultilineMode.Auto;
            }
        }

        private static string Label(MultilineMode mode)
        {
            switch (mode)
            {
                case MultilineMode.Never: return "OFF";
                case MultilineMode.Always: return "ON";
                default: return "Auto";
            }
        }

        private static void Execute(AsyncPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            OptionsPage options = UnacquirableCompletionsPackage.Instance?.Options;
            if (options == null) return;

            options.MultilineMode = Next(options.MultilineMode);
            options.SaveSettingsToStorage();

            string status = "Unacquirable Completions: multi-line " + Label(options.MultilineMode);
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
