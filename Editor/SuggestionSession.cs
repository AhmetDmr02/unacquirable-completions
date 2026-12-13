using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace UnacquirableCompletions
{
    internal sealed class SuggestionStateChangedEventArgs : EventArgs
    {
        public SnapshotSpan? AffectedSpan { get; }
        public SuggestionStateChangedEventArgs(SnapshotSpan? affected) { AffectedSpan = affected; }
    }

    /// <summary>
    /// Owns the inline-suggestion lifecycle for one editor view:
    ///
    ///   keystroke → invalidate current suggestion
    ///             → synchronous 0 ms cache check (exact + prefix extension)
    ///             → debounce N ms
    ///             → snapshot chunk-aligned prefix/suffix
    ///             → call the configured provider (streaming + cancellable)
    ///             → if caret hasn't moved: render ghost text
    ///
    /// Tab accepts; Esc dismisses (handled by <see cref="CommandFilter"/>, which
    /// calls back into this session).
    /// </summary>
    internal sealed class SuggestionSession
    {
        private static readonly object s_propertyKey = new object();
        private static readonly long s_relatedCacheTtlTicks = Stopwatch.Frequency * 15;

        /// <summary>
        /// Session-wide temporary pause toggled via Alt+Shift+M (Tools → Pause Completions).
        /// Resets automatically when Visual Studio restarts so persisted Enabled isn't altered.
        /// </summary>
        public static volatile bool IsTemporarilyPaused;

        public static SuggestionSession GetOrCreate(IWpfTextView view)
        {
            return view.Properties.GetOrCreateSingletonProperty(s_propertyKey, () => new SuggestionSession(view));
        }

        private readonly IWpfTextView _view;
        private readonly CompletionCache _cache = new CompletionCache();

        private CancellationTokenSource _cts;
        private IAdornmentLayer _layer;
        private string _suggestion;          // raw text returned by the provider (may be multi-line)
        // INVARIANT: _anchor and _suggestionSnapshot are always set together in
        // ShowSuggestion and cleared together in DismissSuggestion. If you add
        // another assignment site, maintain this invariant.
        private ITrackingPoint _anchor;      // tracks the cursor position the suggestion is for
        private ITextSnapshot _suggestionSnapshot; // snapshot at which the suggestion was rendered
        private bool _hidePostCursor;        // hides existing post-cursor text on the anchor line while previewing mid-line ghost text
        private bool _suppressBufferEvent;   // set while applying our own edits
        private string _lastSeenProvider;    // provider|url|model identity, for clearing the cache when it changes
        private int _extraLineCount;         // lines 2..N of the current suggestion (0 for single-line)
        private string _statusWhenDone;      // status bar text to restore after a command-triggered request
        private long _suppressUntilTimestamp; // Stopwatch timestamp until which auto-triggers are suppressed after an override

        // Per-view cached file header so DTE COM interop is not hit on every keystroke.
        private string _lastHeaderFilePath;
        private string _cachedFileHeader;

        // Sticky RelatedTypes cache within the current prompt anchor bucket so consecutive
        // keystrokes skip redundant Roslyn semantic walks AND keep the prompt prefix
        // byte-for-byte stable for Ollama's KV cache unless a new identifier is typed.
        private readonly object _relatedLock = new object();
        private int _relatedAnchorStart = -1;
        private int _relatedBudget = -1;
        private long _relatedBuiltTimestamp;
        private string _cachedRelatedBlock;
        private HashSet<string> _knownWindowIdentifiers;

        public event EventHandler<SuggestionStateChangedEventArgs> SuggestionStateChanged;

        private SuggestionSession(IWpfTextView view)
        {
            _view = view;
            _view.TextBuffer.Changed += OnTextBufferChanged;
            _view.Caret.PositionChanged += OnCaretPositionChanged;
            _view.LayoutChanged += OnLayoutChanged;
            _view.Closed += OnClosed;
        }

        public bool HasActiveSuggestion => !string.IsNullOrEmpty(_suggestion);
        public bool ShouldHidePostCursor => _hidePostCursor;

        public int GetAnchorPosition(ITextSnapshot snapshot)
        {
            return _anchor?.GetPosition(snapshot) ?? -1;
        }

        // ---------------------- event handlers ----------------------

        private void OnTextBufferChanged(object sender, TextContentChangedEventArgs e)
        {
            if (_suppressBufferEvent) return;
            if (!ThreadHelper.CheckAccess()) return;
            ThreadHelper.ThrowIfNotOnUIThread();

            // Always dismiss first — any buffer change (user typing, lightbulb,
            // refactoring, formatter) invalidates the current suggestion. Dismissal
            // fires SuggestionStateChanged synchronously so the tagger invalidates
            // before the editor's next layout pass.
            // Never synchronously re-show from cache inside TextBuffer.Changed: during
            // ITextEdit.Apply() the caret has not moved past the typed character yet,
            // which previously anchored cached completions before typed characters ("ear();Cl").
            DismissSuggestion("buffer changed");
            _statusWhenDone = null;

            // Cancel any in-flight request.
            _cts?.Cancel();
            _cts = null;

            if (IsTemporarilyPaused || IsInEscCooldown())
                return;

            OptionsPage opts = TryGetOptions();
            if (opts == null || !opts.Enabled) return;

            _cts = new CancellationTokenSource();
            _ = ScheduleAsync(Math.Max(0, opts.DebounceMs), _cts.Token);
        }

        public void DismissOnEsc()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            DismissSuggestion("esc pressed");
            _cts?.Cancel();
            _cts = null;

            OptionsPage opts = TryGetOptions();
            ArmEscCooldown(opts);
        }

        public void RequestNow(string statusWhenDone)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            DismissSuggestion("requested by command");
            _suppressUntilTimestamp = 0;
            if (IsTemporarilyPaused) return;
            OptionsPage opts = TryGetOptions();
            if (opts == null || !opts.Enabled) return;

            _statusWhenDone = statusWhenDone;
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            _ = ScheduleAsync(0, _cts.Token);
        }

        public void CancelAndDismiss(string reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _cts?.Cancel();
            _cts = null;
            DismissSuggestion(reason);
        }

        private void ArmEscCooldown(OptionsPage opts)
        {
            int cooldownMs = opts?.EscCooldownMs ?? 2000;
            if (cooldownMs <= 0)
            {
                _suppressUntilTimestamp = 0;
                return;
            }
            long ticks = (long)(Stopwatch.Frequency * (cooldownMs / 1000.0));
            _suppressUntilTimestamp = Stopwatch.GetTimestamp() + ticks;
            Logger.Log("Dismiss", $"esc cooldown armed for {cooldownMs}ms");
        }

        private bool IsInEscCooldown()
        {
            long until = Interlocked.Read(ref _suppressUntilTimestamp);
            return until != 0 && Stopwatch.GetTimestamp() < until;
        }

        private void OnCaretPositionChanged(object sender, CaretPositionChangedEventArgs e)
        {
            // Dismisses on ANY caret movement while a suggestion is active.
            // This is broader than strictly necessary but eliminates a class of
            // "ghost text in the wrong place" bugs. Safe with respect to accept:
            // AcceptSuggestion calls DismissSuggestion before applying the edit,
            // so by the time the caret moves to the new end position, there's
            // nothing left to dismiss and the early-return path is taken.
            if (!HasActiveSuggestion) return;
            DismissSuggestion("caret moved");
        }

        private void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e)
        {
            if (HasActiveSuggestion) RedrawGhost();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            _cts?.Cancel();
            DismissSuggestion("view closed");
            _view.TextBuffer.Changed -= OnTextBufferChanged;
            _view.Caret.PositionChanged -= OnCaretPositionChanged;
            _view.LayoutChanged -= OnLayoutChanged;
            _view.Closed -= OnClosed;
        }

        // ---------------------- request flow ----------------------

        private async Task ScheduleAsync(int debounceMs, CancellationToken ct)
        {
            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, ct).ConfigureAwait(false);
                await RequestSuggestionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected — user kept typing.
            }
            catch (Exception ex)
            {
                // Top-level boundary for fire-and-forget. Without a final catch, any
                // unexpected exception escaping RequestSuggestionAsync goes silently
                // to TaskScheduler.UnobservedTaskException — neither logged nor surfaced.
                // Log first, then surface in the status bar.
                Logger.LogException("Error", ex);
                await StatusBar.SetAsync("Unacquirable Completions: " + ex.Message).ConfigureAwait(false);
            }
        }

        private async Task RequestSuggestionAsync(CancellationToken ct)
        {
            // Snapshot context on the UI thread.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (_view.IsClosed || IsTemporarilyPaused || IsInEscCooldown()) return;

            OptionsPage opts = TryGetOptions();
            if (opts == null || !opts.Enabled) return;

            // Clear the cache when the provider or model changes so stale completions are not shown.
            CheckModelChange(opts);

            if (!TrySnapshotWindow(
                    opts,
                    out ITextSnapshot snapshot,
                    out int caret,
                    out int prefixStart,
                    out int suffixEnd,
                    out string codePrefix,
                    out string suffix,
                    out string lineBeforeCursor,
                    out string lineAfterCursor))
            {
                return;
            }

            ITrackingPoint anchor = snapshot.CreateTrackingPoint(caret, PointTrackingMode.Negative);

            string fileHeader = GetCachedFileHeader();
            string cachePrefix = string.IsNullOrEmpty(fileHeader) ? codePrefix : fileHeader + codePrefix;

            // Classify context to decide single-line vs multi-line.
            string contentType = _view.TextBuffer.ContentType?.TypeName?.ToLowerInvariant() ?? "";
            var (decision, source) = MultilineDecider.Decide(opts.MultilineMode, lineBeforeCursor, contentType, lineAfterCursor);
            Logger.Log("MultilineDecision", $"{decision} ({source})");

            List<string> stopTokens = PromptWindow.BuildStopTokens(decision, lineBeforeCursor);

            bool single = decision == MultilineDecision.Single;
            int effectiveMaxLines = single ? 1 : opts.MaxCompletionLines;
            int maxPredict = Math.Max(1, single ? opts.MaxPredictSingleLine : opts.MaxPredictMultiLine);

            Logger.Log("Request", $"caret={caret} prefix={cachePrefix.Length}ch suffix={suffix.Length}ch model={opts.Model} maxLines={effectiveMaxLines} maxPredict={maxPredict}");

            // Cache check — serve from cache if something arrived while debouncing.
            if (TryLookupCache(cachePrefix, suffix, lineAfterCursor, out string cached, out string hitKind))
            {
                Logger.Log("Cache", $"HIT ({hitKind})");
                ShowSuggestion(anchor, cached);
                return;
            }
            Logger.Log("Cache", "MISS");

            int relatedBudget = Math.Max(0, opts.MaxRelatedChars);
            bool wantRelated = opts.IncludeRelatedTypes && relatedBudget > 0 && IsCSharp(contentType);
            string cachedRelated = null;
            bool reuseRelated = wantRelated && TryGetReusableRelatedBlock(prefixStart, relatedBudget, lineBeforeCursor, out cachedRelated);

            Microsoft.CodeAnalysis.Document document = wantRelated && !reuseRelated
                ? RelatedTypes.TryGetDocument(snapshot)
                : null;
            var window = Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(prefixStart, suffixEnd);

            ICompletionProvider provider = ProviderFactory.GetOrCreate(opts);
            var request = new CompletionRequest
            {
                Prefix = cachePrefix,
                Suffix = suffix,
                SingleLine = single,
                MaxLines = effectiveMaxLines,
                AllowLeadingNewline = string.IsNullOrWhiteSpace(lineBeforeCursor),
                MaxTokens = maxPredict,
                Stop = stopTokens,
                Temperature = opts.SendTemperature ? opts.Temperature : (double?)null,
                TopP = opts.SendTopP ? opts.TopP : (double?)null,
            };

            await StatusBar.SetAsync("Unacquirable Completions: thinking…").ConfigureAwait(false);

            string completion;
            try
            {
                string related = cachedRelated;
                if (document != null)
                {
                    string freshRelated = await Task.Run(() => RelatedTypes.TryBuildAsync(document, window, caret, relatedBudget, ct), ct).ConfigureAwait(false);
                    if (freshRelated != null)
                    {
                        related = freshRelated;
                        StoreReusableRelatedBlock(prefixStart, relatedBudget, freshRelated, codePrefix, suffix);
                    }
                    else
                    {
                        // Keep any prior related block from this file if Roslyn timed out or hit a
                        // transient mid-typing syntax hiccup, rather than stripping type context;
                        // if there was none, cache the empty result so plain classes don't re-walk Roslyn.
                        string fallback = GetFallbackRelatedBlock(relatedBudget);
                        if (fallback != null)
                            related = fallback;
                        else
                            StoreReusableRelatedBlock(prefixStart, relatedBudget, string.Empty, codePrefix, suffix);
                    }
                }

                if (!string.IsNullOrEmpty(related))
                {
                    // Place immutable fileHeader first, then stable related declarations, then codePrefix
                    // so every token up to `caret` stays prefix-aligned in the LLM's KV cache.
                    request.Prefix = (fileHeader ?? string.Empty) + related + codePrefix;
                }

                completion = await provider.CompleteAsync(request, ct).ConfigureAwait(false);
            }
            finally
            {
                string status = Interlocked.Exchange(ref _statusWhenDone, null);
                if (status != null) await StatusBar.SetAsync(status).ConfigureAwait(false);
                else await StatusBar.ClearAsync().ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            // Post-process on the background thread — pure CPU work, no UI access needed.
            int rawLen = completion?.Length ?? 0;
            completion = CompletionPostProcessor.Clean(completion, lineBeforeCursor, lineAfterCursor, suffix, effectiveMaxLines);
            Logger.Log("PostProcess", $"in={rawLen}ch out={completion?.Length ?? 0}ch");
            if (completion == null) return;

            // Store the post-processed completion before switching back to the UI thread.
            // The cache is thread-safe so calling Store here is fine.
            _cache.Store(cachePrefix, suffix, completion);
            Logger.Log("Cache", $"STORE (length={completion.Length}ch)");

            // Back to UI to render — re-validate that the world hasn't moved.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (_view.IsClosed) return;
            int currentCaret = _view.Caret.Position.BufferPosition.Position;
            int anchorNow = anchor.GetPosition(_view.TextSnapshot);
            if (currentCaret != anchorNow) return;

            ShowSuggestion(anchor, completion);
        }

        // ---------------------- snapshot & cache helpers ----------------------

        private bool TryLookupCache(string cachePrefix, string suffix, string lineAfterCursor, out string completion, out string hitKind)
        {
            completion = _cache.TryGetExact(cachePrefix, suffix);
            hitKind = "exact";
            if (completion == null)
            {
                completion = _cache.TryGetByExtension(cachePrefix, suffix);
                hitKind = "extension";
            }

            if (string.IsNullOrWhiteSpace(completion))
            {
                completion = null;
                return false;
            }

            if (HasNonWhitespaceAfterCursor(lineAfterCursor))
            {
                completion = CompletionPostProcessor.CapLines(completion, 1);
                if (string.IsNullOrWhiteSpace(completion))
                {
                    completion = null;
                    return false;
                }
            }

            return true;
        }

        private bool TrySnapshotWindow(
            OptionsPage opts,
            out ITextSnapshot snapshot,
            out int caret,
            out int prefixStart,
            out int suffixEnd,
            out string codePrefix,
            out string suffix,
            out string lineBeforeCursor,
            out string lineAfterCursor)
        {
            snapshot = _view.TextSnapshot;
            caret = _view.Caret.Position.BufferPosition.Position;
            prefixStart = PromptWindow.ComputePrefixStart(snapshot, caret, Math.Max(0, opts.MaxPrefixChars));
            suffixEnd = Math.Min(snapshot.Length, caret + Math.Max(0, opts.MaxSuffixChars));
            codePrefix = snapshot.GetText(prefixStart, caret - prefixStart);
            suffix = snapshot.GetText(caret, suffixEnd - caret);

            ITextSnapshotLine caretLine = snapshot.GetLineFromPosition(caret);
            lineBeforeCursor = snapshot.GetText(caretLine.Start.Position, caret - caretLine.Start.Position);
            lineAfterCursor = snapshot.GetText(caret, caretLine.End.Position - caret);

            // Don't send empty-prefix-and-empty-suffix requests (cursor in totally empty file).
            return codePrefix.Length > 0 || suffix.Length > 0;
        }

        private string GetCachedFileHeader()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (!_view.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument doc)
                    || string.IsNullOrEmpty(doc.FilePath))
                {
                    return null;
                }

                if (string.Equals(_lastHeaderFilePath, doc.FilePath, StringComparison.Ordinal))
                    return _cachedFileHeader;

                _lastHeaderFilePath = doc.FilePath;
                _cachedFileHeader = FileHeaderBuilder.TryBuildFileHeader(_view);
                return _cachedFileHeader;
            }
            catch
            {
                return null;
            }
        }

        private bool TryGetReusableRelatedBlock(int prefixStart, int budget, string lineBeforeCursor, out string related)
        {
            lock (_relatedLock)
            {
                if (_knownWindowIdentifiers == null
                    || _relatedAnchorStart != prefixStart
                    || _relatedBudget != budget
                    || Stopwatch.GetTimestamp() - _relatedBuiltTimestamp > s_relatedCacheTtlTicks)
                {
                    related = null;
                    return false;
                }

                // If the user typed an identifier on the current line that wasn't in the window
                // when RelatedTypes last ran (e.g. a newly referenced class or enum), rebuild
                // immediately so the model sees its members right away.
                if (HasUnseenIdentifier(lineBeforeCursor, _knownWindowIdentifiers))
                {
                    related = null;
                    return false;
                }

                related = _cachedRelatedBlock;
                Logger.Log("Context", $"related types: reused {related?.Length ?? 0}ch (0ms)");
                return true;
            }
        }

        private string GetFallbackRelatedBlock(int budget)
        {
            lock (_relatedLock)
            {
                return _relatedBudget == budget && !string.IsNullOrEmpty(_cachedRelatedBlock)
                    ? _cachedRelatedBlock
                    : null;
            }
        }

        private void StoreReusableRelatedBlock(int prefixStart, int budget, string relatedBlock, string codePrefix, string suffix)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            CollectIdentifiers(codePrefix, ids);
            CollectIdentifiers(suffix, ids);

            lock (_relatedLock)
            {
                _relatedAnchorStart = prefixStart;
                _relatedBudget = budget;
                _relatedBuiltTimestamp = Stopwatch.GetTimestamp();
                _cachedRelatedBlock = relatedBlock;
                _knownWindowIdentifiers = ids;
            }
        }

        private static void CollectIdentifiers(string text, HashSet<string> target)
        {
            if (string.IsNullOrEmpty(text)) return;
            int i = 0;
            while (i < text.Length)
            {
                char ch = text[i];
                if (char.IsLetter(ch) || ch == '_')
                {
                    int start = i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                        i++;
                    if (i - start >= 2)
                        target.Add(text.Substring(start, i - start));
                }
                else
                {
                    i++;
                }
            }
        }

        private static bool HasUnseenIdentifier(string lineBeforeCursor, HashSet<string> known)
        {
            if (string.IsNullOrEmpty(lineBeforeCursor)) return false;
            int i = 0;
            while (i < lineBeforeCursor.Length)
            {
                char ch = lineBeforeCursor[i];
                if (char.IsLetter(ch) || ch == '_')
                {
                    int start = i++;
                    while (i < lineBeforeCursor.Length && (char.IsLetterOrDigit(lineBeforeCursor[i]) || lineBeforeCursor[i] == '_'))
                        i++;
                    if (i - start >= 2 && !known.Contains(lineBeforeCursor.Substring(start, i - start)))
                        return true;
                }
                else
                {
                    i++;
                }
            }
            return false;
        }

        // ---------------------- rendering ----------------------

        private void ShowSuggestion(ITrackingPoint anchor, string text)
        {
            _suggestion = text;
            _anchor = anchor;
            _suggestionSnapshot = _view.TextSnapshot;

            // Determine whether the cursor is mid-line so the hiding tagger can suppress
            // the post-cursor text while RedrawGhost renders it after the ghost text.
            // Accepting always inserts at the cursor, preserving existing post-cursor text.
            int anchorPos = anchor.GetPosition(_view.TextSnapshot);
            ITextSnapshotLine anchorLine = _view.TextSnapshot.GetLineFromPosition(anchorPos);
            string textAfterAnchor = _view.TextSnapshot.GetText(anchorPos, anchorLine.End.Position - anchorPos);
            _hidePostCursor = HasNonWhitespaceAfterCursor(textAfterAnchor);

            EnsureLayer();

            string[] lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            int newExtraLineCount = Math.Max(0, lines.Length - 1);

            Logger.Log("Render", $"length={text.Length}ch lines={lines.Length} gap={newExtraLineCount}");

            if (newExtraLineCount != _extraLineCount)
            {
                _extraLineCount = newExtraLineCount;
                // Force the layout engine to re-query GetLineTransform for the anchor
                // line so it allocates (or releases) the extra BottomSpace.  The
                // resulting LayoutChanged event will call RedrawGhost.
                InvalidateAnchorLineTransform();
            }
            else
            {
                RedrawGhost();
            }

            SnapshotSpan? span = ComputeAffectedSpan();
            SuggestionStateChanged?.Invoke(this, new SuggestionStateChangedEventArgs(span));
        }

        private SnapshotSpan? ComputeAffectedSpan()
        {
            if (_anchor == null || _suggestionSnapshot == null) return null;
            try
            {
                // Use _suggestionSnapshot (the snapshot at render time) so the
                // invalidation span is in the same coordinate space as the emitted
                // tag. Covering the whole line (not just cursor→end) is cheap and
                // prevents the editor from missing the update when snapshots skew.
                int pos = _anchor.GetPosition(_suggestionSnapshot);
                ITextSnapshotLine line = _suggestionSnapshot.GetLineFromPosition(pos);
                return new SnapshotSpan(_suggestionSnapshot, line.Start.Position,
                                        line.End.Position - line.Start.Position);
            }
            catch (ArgumentException ex)
            {
                Logger.LogException("ComputeAffectedSpan", ex);
                return null;
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogException("ComputeAffectedSpan", ex);
                return null;
            }
        }

        private void EnsureLayer()
        {
            if (_layer != null) return;
            try
            {
                _layer = _view.GetAdornmentLayer(TextViewListener.GhostTextLayerName);
            }
            catch (Exception ex)
            {
                // GetAdornmentLayer throws if no matching definition exists for this view.
                // Bare catch is justified: this is the must-not-throw boundary documented
                // in the 1.0.2 hotfix. Leave _layer null; RedrawGhost guards against it.
                Logger.LogException("Render", ex);
            }
        }

        private void RedrawGhost()
        {
            if (_layer == null || _anchor == null || string.IsNullOrEmpty(_suggestion)) return;
            try
            {
                _layer.RemoveAllAdornments();

                int pos = _anchor.GetPosition(_view.TextSnapshot);
                if (pos > _view.TextSnapshot.Length) return;
                var anchorPoint = new SnapshotPoint(_view.TextSnapshot, pos);

                ITextViewLine line = _view.GetTextViewLineContainingBufferPosition(anchorPoint);
                if (line == null) return;

                // Use the editor's typeface so ghost text aligns with real code.
                var typeface = _view.FormattedLineSource.DefaultTextProperties.Typeface;
                double emSize = _view.FormattedLineSource.DefaultTextProperties.FontRenderingEmSize;

                var brush = new SolidColorBrush(Color.FromArgb(140, 150, 150, 150));
                brush.Freeze();

                string[] lines = _suggestion.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
                double firstLeft = line.GetCharacterBounds(anchorPoint).Left;
                double restLeft = line.TextLeft;

                // The ILineTransformSource has already allocated (lines.Length - 1) * TextHeight
                // of extra BottomSpace below the anchor line's text.  Place line 0 at the normal
                // text row and lines 1..N inside that reserved gap — never at real-code positions.
                double rowHeight = line.TextHeight;
                var positions = new (double Left, double Top, double Height)[lines.Length];
                positions[0] = (firstLeft, line.TextTop, rowHeight);
                for (int i = 1; i < lines.Length; i++)
                {
                    positions[i] = (restLeft, line.TextBottom + (i - 1) * rowHeight, rowHeight);
                }

                // Container Canvas so all lines move together if anything reflows.
                var canvas = new Canvas
                {
                    IsHitTestVisible = false,
                    Background = null,
                };

                // blue bar to the left of the suggestion so we can be 100% sure
                // the ghost text is ours and not from IntelliCode/Copilot/etc.
                // Spans from the top of the first rendered line to the bottom of the last.
                var markerBrush = new SolidColorBrush(Color.FromRgb(0, 138, 203));
                markerBrush.Freeze();
                double markerTop = positions[0].Top + 1;
                double markerBottom = positions[positions.Length - 1].Top + positions[positions.Length - 1].Height - 1;
                var marker = new System.Windows.Shapes.Rectangle
                {
                    Width = 3,
                    Height = Math.Max(1, markerBottom - markerTop),
                    Fill = markerBrush,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(marker, _view.ViewportLeft + 2);
                Canvas.SetTop(marker, markerTop);
                canvas.Children.Add(marker);

                string hiddenTail = null;
                if (_hidePostCursor)
                {
                    ITextSnapshotLine snapshotLine = _view.TextSnapshot.GetLineFromPosition(pos);
                    hiddenTail = _view.TextSnapshot.GetText(pos, snapshotLine.End.Position - pos);
                }
                Brush tailBrush = _view.FormattedLineSource.DefaultTextProperties.ForegroundBrush ?? brush;

                for (int i = 0; i < lines.Length; i++)
                {
                    var tb = new TextBlock
                    {
                        FontFamily = typeface.FontFamily,
                        FontWeight = typeface.Weight,
                        FontStretch = typeface.Stretch,
                        FontSize = emSize,
                        IsHitTestVisible = false,
                        TextWrapping = TextWrapping.NoWrap,
                    };
                    tb.Inlines.Add(new Run(lines[i])
                    {
                        Foreground = brush,
                        FontStyle = FontStyles.Italic,
                    });
                    if (i == 0 && !string.IsNullOrEmpty(hiddenTail))
                    {
                        tb.Inlines.Add(new Run(hiddenTail)
                        {
                            Foreground = tailBrush,
                            FontStyle = typeface.Style,
                        });
                    }
                    Canvas.SetLeft(tb, positions[i].Left);
                    Canvas.SetTop(tb, positions[i].Top);
                    canvas.Children.Add(tb);
                }

                _layer.AddAdornment(
                    AdornmentPositioningBehavior.TextRelative,
                    new SnapshotSpan(anchorPoint, 0),
                    tag: null,
                    adornment: canvas,
                    removedCallback: null);
            }
            catch (Exception ex)
            {
                // Bare catch is justified: this is the must-not-throw boundary documented
                // in the 1.0.2 hotfix. Called from OnLayoutChanged on the UI thread, an
                // escaping exception would propagate into the editor's layout pass.
                Logger.LogException("Render", ex);
            }
        }

        public void DismissSuggestion(string reason = null)
        {
            bool wasActive = HasActiveSuggestion;
            if (wasActive) Logger.Log("Dismiss", reason ?? "(unspecified)");

            // Capture span BEFORE clearing state. ComputeAffectedSpan uses
            // _suggestionSnapshot so the invalidation is in the same coordinate
            // space as the tag that was emitted — critical when the buffer has
            // already advanced to a new snapshot by the time we dismiss.
            SnapshotSpan? affectedSpan = ComputeAffectedSpan();

            int prevExtraLineCount = _extraLineCount;
            ITrackingPoint prevAnchor = _anchor;

            _suggestion = null;
            _anchor = null;
            _suggestionSnapshot = null;
            _hidePostCursor = false;
            _extraLineCount = 0;
            _layer?.RemoveAllAdornments();

            // Release the reserved vertical space so the layout engine stops pushing
            // real lines down below the old anchor.
            if (prevExtraLineCount > 0 && prevAnchor != null)
                InvalidateAnchorLineTransformAt(prevAnchor);

            // Fire after state is cleared so GetTags sees no active suggestion and emits no tag.
            SuggestionStateChanged?.Invoke(this, new SuggestionStateChangedEventArgs(affectedSpan));
        }

        // ---------------------- line transform support ----------------------

        /// <summary>
        /// Called by <see cref="GhostTextLineTransformSource"/> for every line during
        /// layout.  Returns the number of extra suggestion lines that need vertical
        /// space below <paramref name="line"/>, or 0 if this line is not the anchor.
        /// </summary>
        internal int GetExtraLinesFor(ITextViewLine line)
        {
            if (_extraLineCount <= 0 || _anchor == null) return 0;
            try
            {
                int anchorPos = _anchor.GetPosition(_view.TextSnapshot);
                if (line.ContainsBufferPosition(new SnapshotPoint(_view.TextSnapshot, anchorPos)))
                    return _extraLineCount;
            }
            catch (ArgumentException ex)
            {
                // Tracking-point GetPosition can throw if the snapshot is mid-replace.
                Logger.LogException("Render", ex);
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogException("Render", ex);
            }
            return 0;
        }

        private void InvalidateAnchorLineTransform()
            => InvalidateAnchorLineTransformAt(_anchor);

        private void InvalidateAnchorLineTransformAt(ITrackingPoint anchor)
        {
            if (anchor == null) return;
            try
            {
                int pos = anchor.GetPosition(_view.TextSnapshot);
                var anchorPoint = new SnapshotPoint(_view.TextSnapshot, pos);
                ITextViewLine anchorLine = _view.GetTextViewLineContainingBufferPosition(anchorPoint);
                if (anchorLine == null) return;
                // Keep the line at its current viewport-relative y position; the layout
                // engine will re-query GetLineTransform and adjust the bottom space.
                _view.DisplayTextLineContainingBufferPosition(
                    anchorPoint,
                    anchorLine.Top - _view.ViewportTop,
                    ViewRelativePosition.Top);
            }
            catch (ArgumentException ex)
            {
                Logger.LogException("Render", ex);
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogException("Render", ex);
            }
        }

        // ---------------------- accept ----------------------

        /// <summary>
        /// Inserts the ghosted text into the buffer at the anchor and moves
        /// the caret to the end of the inserted span, preserving any existing
        /// post-cursor text on the line.
        /// </summary>
        public bool AcceptSuggestion()
        {
            if (!HasActiveSuggestion || _anchor == null) return false;

            ITextSnapshot beforeSnapshot = _view.TextSnapshot;
            int pos = _anchor.GetPosition(beforeSnapshot);
            int caretPos = _view.Caret.Position.BufferPosition.Position;

            // Never insert at a skewed anchor (e.g. if an edit ever advanced the caret past a
            // Negative-tracking anchor, which would insert "ear();" before "Cl" -> "ear();Cl").
            if (pos != caretPos)
            {
                DismissSuggestion("anchor/caret mismatch on accept");
                return false;
            }

            string text = _suggestion;

            // Clear visual state first so the buffer-changed handler doesn't
            // try to redraw stale state, and close any open VS IntelliSense popup
            // so it doesn't linger or commit a duplicate symbol after our insertion.
            DismissSuggestion();
            DismissEditorCompletionPopups();

            _suppressBufferEvent = true;
            try
            {
                ITextSnapshot current = _view.TextSnapshot;
                if (current != beforeSnapshot)
                    pos = _view.Caret.Position.BufferPosition.Position;

                // Defensive check against any prefix echo relative to current line text before pos.
                ITextSnapshotLine lineBeforeEdit = current.GetLineFromPosition(pos);
                string linePrefix = current.GetText(lineBeforeEdit.Start.Position, pos - lineBeforeEdit.Start.Position);
                text = StripResidualEcho(text, linePrefix);
                if (string.IsNullOrEmpty(text))
                    return false;

                using (var edit = _view.TextBuffer.CreateEdit())
                {
                    edit.Insert(pos, text);
                    edit.Apply();
                }
                int newPos = pos + text.Length;
                if (newPos <= _view.TextSnapshot.Length)
                {
                    _view.Caret.MoveTo(new SnapshotPoint(_view.TextSnapshot, newPos));
                }
            }
            finally
            {
                _suppressBufferEvent = false;
            }
            return true;
        }

        private void DismissEditorCompletionPopups()
        {
            try
            {
                if (Package.GetGlobalService(typeof(SComponentModel)) is IComponentModel cm)
                {
                    cm.GetService<ICompletionBroker>()?.DismissAllSessions(_view);
                    cm.GetService<IAsyncCompletionBroker>()?.GetSession(_view)?.Dismiss();
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("Accept", ex);
            }
        }

        private static string StripResidualEcho(string completion, string lineBeforeCursor)
        {
            if (string.IsNullOrEmpty(completion) || string.IsNullOrEmpty(lineBeforeCursor))
                return completion;

            int checkLen = Math.Min(lineBeforeCursor.Length, 40);
            for (int n = checkLen; n >= 2; n--)
            {
                string tail = lineBeforeCursor.Substring(lineBeforeCursor.Length - n);
                if (completion.StartsWith(tail, StringComparison.Ordinal))
                    return completion.Substring(n);
            }
            return completion;
        }

        // ---------------------- cache helpers ----------------------

        /// <summary>Clears the cache when the provider, endpoint or model has changed since the last request.</summary>
        private void CheckModelChange(OptionsPage opts)
        {
            //the multi-line mode is part of it: cached single-line results must not answer a multi-line request
            string identity = opts == null ? string.Empty : ProviderFactory.Identity(opts) + "|" + opts.MultilineMode;
            if (_lastSeenProvider != null && _lastSeenProvider != identity)
            {
                _cache.Clear();
                Logger.Log("Cache", $"CLEAR (provider changed: {_lastSeenProvider} -> {identity})");
            }
            _lastSeenProvider = identity;
        }

        // ---------------------- options access ----------------------

        private static OptionsPage TryGetOptions()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (UnacquirableCompletionsPackage.Instance != null)
                    return UnacquirableCompletionsPackage.Instance.Options;

                // Force-load the package if MEF beat the auto-load.
                if (Package.GetGlobalService(typeof(SVsShell)) is IVsShell shell)
                {
                    var pkgGuid = new Guid(UnacquirableCompletionsPackage.PackageGuidString);
                    shell.LoadPackage(ref pkgGuid, out _);
                }
                return UnacquirableCompletionsPackage.Instance?.Options;
            }
            catch (COMException ex)
            {
                Logger.LogException("Options", ex);
                return null;
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogException("Options", ex);
                return null;
            }
        }

        // ---------------------- mid-line helpers ----------------------

        private static bool IsCSharp(string contentType)
            => contentType == "csharp" || contentType.StartsWith("csharp", StringComparison.Ordinal);

        private static bool HasNonWhitespaceAfterCursor(string lineAfterCursor)
            => !string.IsNullOrWhiteSpace(lineAfterCursor);
    }
}
