using System;
using System.Net;
using System.Text.RegularExpressions;

namespace MusicBeePlugin
{
    public static class GoogleLyricsConverter
    {
        private static readonly Regex BreakRegex = new Regex(
            @"<br[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CloseDivRegex = new Regex(
            @"</div\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HtmlTagRegex = new Regex(
            @"<[^>]*>",
            RegexOptions.Compiled);

        private static readonly Regex GoogleSourceUrlRegex = new Regex(
            @"^SourceURL:https?://(?:www\.)?google\.[^/\s]+/search[^\r\n]*lyrics",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ExcessiveBlankLinesRegex = new Regex(
            @"(\r?\n){3,}",
            RegexOptions.Compiled);

        /// <summary>
        /// Converts Google marked-up lyrics HTML (from Windows HTML clipboard format) to plain text.
        /// Based on TimeManager3's GoogleLyrics converter.
        /// </summary>
        public static string ConvertHtmlToPlainText(string html)
        {
            if (string.IsNullOrEmpty(html))
                return string.Empty;

            int idx = html.IndexOf('<');
            if (idx == -1)
                return string.Empty;

            string text = html.Substring(idx);
            text = BreakRegex.Replace(text, "\n");
            text = CloseDivRegex.Replace(text, "\n\n");
            text = HtmlTagRegex.Replace(text, string.Empty);
            text = WebUtility.HtmlDecode(text);
            text = text.Replace("\r\n", "\n").Replace("\r", "\n");
            text = ExcessiveBlankLinesRegex.Replace(text, "\n\n");
            return text.Trim();
        }

        /// <summary>
        /// Detects whether the HTML clipboard payload comes from Google lyrics search results
        /// and extracts plain-text lyrics if so.
        /// </summary>
        public static bool TryExtractFromHtml(string htmlClipboard, out string lyrics)
        {
            if (string.IsNullOrEmpty(htmlClipboard))
            {
                lyrics = string.Empty;
                return false;
            }

            bool isGoogle = htmlClipboard.IndexOf("data-lyricid", StringComparison.OrdinalIgnoreCase) >= 0
                            || GoogleSourceUrlRegex.IsMatch(htmlClipboard);

            if (!isGoogle)
            {
                lyrics = string.Empty;
                return false;
            }

            lyrics = ConvertHtmlToPlainText(htmlClipboard);
            return !string.IsNullOrEmpty(lyrics);
        }
    }
}
