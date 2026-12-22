using System.Text.RegularExpressions;

namespace WorkshopPublisher;

internal static class ChangeNotes
{
    // Descriptions use the Steam rich-text renderer. Change notes don't. Avoid
    // arbitrary [...] removal: radar labels, units and key names are valid text.
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Tags = @"b|i|u|s|strike|spoiler|color|size|font|noparse|url|img|previewyoutube|previewimg|video|youtube|steamid|email|sub|sup|anchor|highlight|underline|screenshot|storepage|float|border|expand|excerpt|tradeoffer|preview|actionbutton|button|small|dynamiclink|doclink";
    private const string Blocks = @"list|olist|h[1-6]|quote|code|pre|hr|br|table|tr|td|th|center|left|right|p|div|indent|ul|ol|li|grid|row|cell";
    private static readonly Regex Inline = new(@"\[/?(?:" + Tags + @")(?:[= \t][^\]\r\n]*)?\]", Options);
    private static readonly Regex Block = new(@"\[/?(?:" + Blocks + @")(?:[= \t][^\]\r\n]*)?\]", Options);
    private static readonly Regex Link = new(@"\[url=([^\r\n\]]+)\]([^\[]*)\[/url\]", Options);
    private static readonly Regex MarkdownLink = new(@"!?\[([^\]\r\n]+)\]\((https?://[^\s)]+)\)", Options);
    private static readonly Regex Html = new(@"</?(?:br|p|div|ul|ol|li|b|i|strong|em|code|h[1-6])\s*/?>", Options);
    private static readonly Regex LineMarker = new(@"^(?:#{1,6}\s+|>\s+|(?:[-*+•‣]|\d+[.)])\s+)");
    private static readonly Regex Emphasis = new(@"(?<![\w])(?<mark>\*{1,3}|_{1,3}|~~)(?<text>\S(?:.*?\S)?)\k<mark>(?![\w])", RegexOptions.None, TimeSpan.FromSeconds(1));

    internal static string FromRelease(string tag, string text)
    {
        // Keep GitHub links on GitHub. Drop only generated attribution, not a
        // substantive PR title when it is the only change the author provided.
        var body = Plain(text);
        body = Regex.Replace(body, @"(?im)^(?:What['’]s Changed:?|New Contributors:?|Full Changelog:? *(?:\(?https?://github\.com/\S+)?|- @\S+ made their first contribution in https://github\.com/\S+)$\n?", "");
        body = Regex.Replace(body, @"(?im)^(- .+?) by @\S+ in https://github\.com/\S+/pull/\d+$", "$1");
        var lines = body.Split('\n');
        string title = lines[0];
        var clean = lines.Where(line => !line.Equals("- Release " + title, StringComparison.OrdinalIgnoreCase));
        var notes = string.Join('\n', clean).Trim();
        if (notes.Length == 0 || notes == tag) return tag;
        return notes.StartsWith(tag, StringComparison.Ordinal) ? notes : $"{tag}\n\n{notes}";
    }

    internal static string Plain(string text)
    {
        var value = text.ReplaceLineEndings("\n").Replace("\u00a0", " ");
        value = Link.Replace(value, m => AsLink(m.Groups[2].Value, m.Groups[1].Value.Trim('"', '\'')));
        value = MarkdownLink.Replace(value, m => AsLink(m.Groups[1].Value, m.Groups[2].Value));
        value = Inline.Replace(value, "");
        value = Block.Replace(value, m => m.Value.Contains("code", StringComparison.OrdinalIgnoreCase) ? "" : "\n");
        value = Regex.Replace(value, @"[ \t]*\n?[ \t]*\[\*\][ \t]*", "\n- ");
        value = Html.Replace(value, m => m.Value.ToLowerInvariant() switch
        {
            "<li>" => "\n- ", "<br>" or "<br/>" or "<br />" or "</p>" or "</div>" => "\n", _ => ""
        });
        var lines = new List<string>();
        foreach (var raw in value.Split('\n'))
        {
            var line = raw.Trim().Replace("\t", " ");
            if (line.StartsWith("```") || line is "---" or "***") continue;
            var marker = LineMarker.Match(line);
            if (marker.Success)
            {
                var bullet = line[0] is not ('#' or '>');
                line = (bullet ? "- " : "") + line[marker.Length..].TrimStart();
            }
            line = Emphasis.Replace(line.Replace("`", ""), "${text}").Trim();
            if (line == "-") continue;
            if (line.Length != 0 || (lines.Count > 0 && lines[^1].Length > 0)) lines.Add(line);
        }
        return string.Join('\n', lines).TrimEnd();
    }

    private static string AsLink(string title, string url) =>
        title.Length == 0 || title == url ? url : $"{title} ({url})";
}
