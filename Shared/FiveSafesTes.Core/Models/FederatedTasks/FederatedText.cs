using System.Globalization;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>Free text the orchestrator stores and shows to people (permit numbers, an administrator's name and reason).</summary>
    public static class FederatedText
    {
        /// <summary>
        /// True when every character shows as itself: no control characters (except line breaks, when allowed), no invisible
        /// or direction-changing ones (Unicode Cf), no line or paragraph separators, and no lone surrogates (broken Unicode).
        /// </summary>
        public static bool IsVisible(string value, bool allowLineBreaks = false)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }
                if (char.IsSurrogate(value[i])) return false;
                if (allowLineBreaks && value[i] is '\n' or '\r') continue;
                if (char.GetUnicodeCategory(value[i]) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            }
            return true;
        }
    }
}
