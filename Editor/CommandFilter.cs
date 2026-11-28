using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Text.Editor;

namespace UnacquirableCompletions
{
    /// <summary>
    /// Sits in the editor's IOleCommandTarget chain and steals Tab / Escape
    /// when (and only when) a suggestion is currently visible.
    ///
    /// Tab → accept the suggestion (insert into buffer, move caret).
    /// Esc → dismiss the suggestion.
    ///
    /// All other commands (including Tab when there's no suggestion) flow
    /// through unchanged so we don't break the editor's normal behavior.
    /// </summary>
    internal sealed class CommandFilter : IOleCommandTarget
    {
        public IOleCommandTarget Next { get; set; }
        private readonly IWpfTextView _view;
        private bool? _attached; // cached ViewFilter.ShouldAttach result; logged once per filter instance

        public CommandFilter(IWpfTextView view)
        {
            _view = view;
        }

        public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
        {
            return Next?.QueryStatus(ref pguidCmdGroup, cCmds, prgCmds, pCmdText)
                   ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
        }

        public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
        {
            try
            {
                // Defense-in-depth backstop: even though CommandFilterProvider already
                // gates attachment via ViewFilter.ShouldAttach, this filter must never
                // create a SuggestionSession on a non-document view. Cache the result
                // so we don't log+recompute on every keystroke.
                if (_attached == null)
                    _attached = ViewFilter.ShouldAttach(_view, "CommandFilter.Exec");
                if (!_attached.Value)
                    return Next?.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut)
                           ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;

                var session = SuggestionSession.GetOrCreate(_view);

                if (pguidCmdGroup == VSConstants.VSStd2K)
                {
                    var id = (VSConstants.VSStd2KCmdID)nCmdID;
                    if (session.HasActiveSuggestion)
                    {
                        if (id == VSConstants.VSStd2KCmdID.TAB || id == VSConstants.VSStd2KCmdID.BACKTAB)
                        {
                            if (session.AcceptSuggestion())
                            {
                                Logger.Log("Command", "TAB accepted");
                                return VSConstants.S_OK;
                            }
                        }
                        else if (id == VSConstants.VSStd2KCmdID.CANCEL)
                        {
                            session.DismissOnEsc();
                            Logger.Log("Command", "ESC dismissed");
                            return VSConstants.S_OK;
                        }
                        else if (id == VSConstants.VSStd2KCmdID.RETURN)
                        {
                            // Pressing Enter while a ghost is showing should drop it
                            // and let the editor handle the newline normally.
                            session.DismissSuggestion("return pressed");
                            Logger.Log("Command", "RETURN dismissed");
                            // fall through
                        }
                    }
                    else if (id == VSConstants.VSStd2KCmdID.CANCEL)
                    {
                        // Pressing Esc while a request is in-flight ("thinking…") also cancels it
                        // and arms the Esc cooldown while still letting Esc flow to the editor.
                        session.DismissOnEsc();
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogException("Command", ex);
            }
            catch (ArgumentException ex)
            {
                Logger.LogException("Command", ex);
            }
            catch (COMException ex)
            {
                Logger.LogException("Command", ex);
            }

            return Next?.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut)
                   ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
        }
    }
}
