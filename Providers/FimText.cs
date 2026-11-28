using System;
using System.Collections.Generic;

namespace UnacquirableCompletions
{
    internal static class FimText
    {
        private static readonly string[] s_sentinels =
        {
            "<|endoftext|>", "<|fim_pad|>", "<|file_sep|>", "<|fim_middle|>", "<|fim_prefix|>", "<|fim_suffix|>",
            "<|im_end|>", "<|im_start|>", "<EOT>", "<PRE>", "<SUF>", "<MID>",
            "<fim_prefix>", "<fim_suffix>", "<fim_middle>", "<file_sep>",
            "<｜fim▁begin｜>", "<｜fim▁hole｜>", "<｜fim▁end｜>", "<｜end▁of▁sentence｜>",
        };

        public static IReadOnlyList<string> OllamaStops { get; } = new[]
        {
            "<|endoftext|>", "<|fim_pad|>", "<|file_sep|>", "<EOT>", "<|im_end|>", "<|im_start|>",
        };

        public static int IndexOfSentinel(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            int earliest = -1;
            foreach (string sentinel in s_sentinels)
            {
                int idx = s.IndexOf(sentinel, StringComparison.Ordinal);
                if (idx >= 0 && (earliest < 0 || idx < earliest))
                    earliest = idx;
            }
            return earliest;
        }

        public static string StripSentinels(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            int idx = IndexOfSentinel(s);
            return idx >= 0 ? s.Substring(0, idx) : s;
        }

        public static string BuildPrompt(FimTemplate template, string prefix, string suffix)
        {
            prefix = prefix ?? string.Empty;
            suffix = suffix ?? string.Empty;
            switch (template)
            {
                case FimTemplate.Qwen:
                    return "<|fim_prefix|>" + prefix + "<|fim_suffix|>" + suffix + "<|fim_middle|>";
                case FimTemplate.DeepSeek:
                    return "<｜fim▁begin｜>" + prefix + "<｜fim▁hole｜>" + suffix + "<｜fim▁end｜>";
                case FimTemplate.CodeLlama:
                    return "<PRE> " + prefix + " <SUF>" + suffix + " <MID>";
                case FimTemplate.StarCoder:
                    return "<fim_prefix>" + prefix + "<fim_suffix>" + suffix + "<fim_middle>";
                default:
                    return prefix;
            }
        }

        public static string EndToken(FimTemplate template)
        {
            switch (template)
            {
                case FimTemplate.Qwen:
                case FimTemplate.StarCoder:
                    return "<|endoftext|>";
                case FimTemplate.DeepSeek:
                    return "<｜end▁of▁sentence｜>";
                case FimTemplate.CodeLlama:
                    return "<EOT>";
                default:
                    return null;
            }
        }
    }
}
