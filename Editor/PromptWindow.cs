using System;
using System.Collections.Generic;
#if !TEST
using Microsoft.VisualStudio.Text;
#endif

namespace UnacquirableCompletions
{
    /// <summary>
    /// Pure helpers for slicing the prompt window around the caret without thrashing
    /// the LLM's prefix KV cache on every keystroke, and for choosing server stop tokens.
    /// </summary>
    internal static class PromptWindow
    {
        public const int AnchorStride = 512;
        private const int MaxLineSnapLookahead = 128;

#if !TEST
        public static int ComputePrefixStart(ITextSnapshot snapshot, int caret, int maxPrefixChars)
        {
            if (snapshot == null) return 0;
            return ComputePrefixStartCore(caret, maxPrefixChars, snapshot.Length, i => snapshot[i]);
        }
#endif

        public static int ComputePrefixStart(string buffer, int caret, int maxPrefixChars)
        {
            if (buffer == null) return 0;
            return ComputePrefixStartCore(caret, maxPrefixChars, buffer.Length, i => buffer[i]);
        }

        private static int ComputePrefixStartCore(int caret, int maxPrefixChars, int length, Func<int, char> charAt)
        {
            if (maxPrefixChars <= 0) return Math.Max(0, Math.Min(caret, length));
            caret = Math.Max(0, Math.Min(caret, length));
            if (caret <= maxPrefixChars) return 0;

            // Quantize the window start down to a coarse stride so consecutive keystrokes
            // keep the exact same starting offset (and BPE tokenization) instead of shifting
            // token #0 by +1 character per keystroke and busting 100% of the KV cache.
            // Quantizing down (never up) means the model always sees >= maxPrefixChars of context.
            int stride = Math.Min(AnchorStride, Math.Max(1, maxPrefixChars / 4));
            int rawStart = caret - maxPrefixChars;
            int aligned = (rawStart / stride) * stride;
            if (aligned <= 0) return 0;

            // Snap forward to the start of the next line (within a small lookahead that depends
            // ONLY on `aligned`, never on `caret`) so the prompt never opens mid-identifier and
            // `prefixStart` remains 100% constant across all `stride` consecutive keystrokes.
            int lookaheadEnd = Math.Min(caret, aligned + MaxLineSnapLookahead);
            for (int i = aligned; i < lookaheadEnd; i++)
            {
                if (charAt(i) == '\n')
                    return i + 1;
            }
            return aligned;
        }

        public static List<string> BuildStopTokens(MultilineDecision decision, string lineBeforeCursor)
        {
            var stops = new List<string> { "\n\n\n" };
            if (decision == MultilineDecision.Single)
            {
                // When the cursor sits on an empty/indented line in single-line mode, FIM models
                // frequently emit a single leading '\n' before the code line (which Filter 2 of
                // CompletionPostProcessor strips). Putting bare "\n" in server stop sequences
                // truncates at token #1 and returns an empty string. Use double-newline as the
                // server backstop and let streaming stop right after the first non-empty line.
                if (string.IsNullOrWhiteSpace(lineBeforeCursor))
                {
                    stops.Add("\n\n");
                    stops.Add("\r\n\r\n");
                }
                else
                {
                    stops.Add("\n");
                }
            }
            return stops;
        }
    }
}
