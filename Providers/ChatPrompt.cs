using System;

namespace UnacquirableCompletions
{
    internal static class ChatPrompt
    {
        public const string CursorMarker = "<CURSOR>";

        public const string SystemMessage =
            "You are an inline code completion engine inside an IDE. " +
            "The user sends source code containing a " + CursorMarker + " marker. " +
            "Reply with ONLY the exact text to insert at " + CursorMarker + ": no explanations, no markdown, no code fences. " +
            "Never repeat code that already appears before or after the marker. " +
            "Match the surrounding indentation and style. If nothing should be inserted, reply with an empty message.";

        public static string BuildUserMessage(string prefix, string suffix, bool singleLine)
        {
            prefix = prefix ?? string.Empty;
            suffix = suffix ?? string.Empty;
            string scope = singleLine
                ? "Complete only the rest of the current line."
                : "Complete the next few lines, stopping where the code naturally pauses.";

            string lineBefore = prefix.Substring(prefix.LastIndexOf('\n') + 1).TrimEnd('\r');
            string anchor = lineBefore.Trim().Length == 0
                ? "The cursor is at the start of an empty line."
                : "The current line so far is `" + lineBefore.Trim() + "`; your reply continues it directly after its last character.";

            return scope + " " + anchor + "\n\n" + prefix + CursorMarker + suffix;
        }

        //chat models often copy a line from below the cursor instead of writing new code
        public static bool RepeatsFollowingCode(string reply, string suffix)
        {
            if (string.IsNullOrEmpty(reply) || string.IsNullOrEmpty(suffix)) return false;
            string trimmed = reply.Trim();
            return trimmed.Length >= 12 && suffix.IndexOf(trimmed, StringComparison.Ordinal) >= 0;
        }

        public static string CleanReply(string reply)
        {
            if (string.IsNullOrEmpty(reply)) return reply;
            string s = reply.Replace(CursorMarker, string.Empty);

            string trimmed = s.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNewline = trimmed.IndexOf('\n');
                int closing = trimmed.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNewline >= 0 && closing > firstNewline)
                    s = trimmed.Substring(firstNewline + 1, closing - firstNewline - 1).TrimEnd('\r', '\n');
                else if (firstNewline >= 0)
                    s = trimmed.Substring(firstNewline + 1);
                else
                    s = string.Empty;
            }
            return s;
        }
    }
}
