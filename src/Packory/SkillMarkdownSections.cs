namespace Packory;

/// <summary>Lightweight index of standalone ATX headings in approved Markdown.</summary>
internal static class SkillMarkdownSections
{
    private const int MaxHeadingsPerFile = 256;

    internal sealed record Section(int Line, string Heading, int Start, int End);

    internal static IReadOnlyList<Section> Index(string markdown)
    {
        var sections = new List<Section>();
        var position = 0;
        var lineNumber = 0;
        var fence = (Marker: '\0', Length: 0);
        var listIndent = 0;
        var frontmatterEnd = FrontmatterEnd(markdown);
        while (position < markdown.Length)
        {
            var start = position;
            var line = ReadLine(markdown, ref position);
            lineNumber++;
            if (start < frontmatterEnd) continue;

            var indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            if (indent > 3) continue;
            line = line[indent..];

            if (fence.Length > 0)
            {
                var closing = PrefixLength(line, fence.Marker);
                if (closing >= fence.Length && line[closing..].Trim().IsEmpty)
                    fence = default;
                continue;
            }

            // This index only exposes standalone headings. A list item can open
            // a nested code fence on the marker line, so ignore its continuation.
            if (listIndent > 0)
            {
                if (line.IsEmpty || line.Trim().IsEmpty || indent >= listIndent || line[0] == '\t')
                    continue;
                listIndent = 0;
            }

            listIndent = ListContentIndent(line, indent);
            if (listIndent > 0) continue;

            if (!line.IsEmpty && line[0] is ('~' or '`'))
            {
                var marker = line[0];
                var length = PrefixLength(line, marker);
                if (length >= 3 && (marker == '~' || !line[length..].Contains(marker)))
                    fence = (marker, length);
                continue;
            }

            var level = PrefixLength(line, '#');
            if (level is < 1 or > 6 || (level < line.Length && line[level] is not (' ' or '\t')))
                continue;

            if (sections.Count > 0) sections[^1] = sections[^1] with { End = start };
            if (sections.Count == MaxHeadingsPerFile) break;

            var title = line[level..].TrimEnd();
            var closingStart = title.Length;
            while (closingStart > 0 && title[closingStart - 1] == '#') closingStart--;
            if (closingStart > 0 && title[closingStart - 1] is (' ' or '\t'))
                title = title[..closingStart].TrimEnd();

            sections.Add(new Section(lineNumber, title.TrimStart().ToString(), start, markdown.Length));
        }

        return sections;
    }

    private static int FrontmatterEnd(string markdown)
    {
        var position = 0;
        if (!ReadLine(markdown, ref position).TrimStart('\uFEFF').TrimEnd().SequenceEqual("---"))
            return 0;

        while (position < markdown.Length)
            if (ReadLine(markdown, ref position).TrimEnd().SequenceEqual("---")) return position;
        return 0;
    }

    private static ReadOnlySpan<char> ReadLine(string markdown, ref int position)
    {
        var start = position;
        var separator = markdown.AsSpan(start).IndexOfAny('\r', '\n');
        var end = separator < 0 ? markdown.Length : start + separator;
        position = end;
        if (position < markdown.Length && markdown[position++] == '\r' &&
            position < markdown.Length && markdown[position] == '\n')
            position++;
        return markdown.AsSpan(start, end - start);
    }

    private static int ListContentIndent(ReadOnlySpan<char> line, int indent)
    {
        var markerLength = ListMarkerLength(line);
        if (markerLength == 0) return 0;

        var markerEnd = indent + markerLength;
        var index = markerLength;
        var contentColumn = markerEnd;
        while (index < line.Length && line[index] is ' ' or '\t')
            contentColumn += line[index++] == '\t' ? 4 - contentColumn % 4 : 1;

        var padding = contentColumn - markerEnd;
        // An empty item or a marker followed by indented code uses one column.
        return index == line.Length || padding > 4 ? markerEnd + 1 : contentColumn;
    }

    private static int ListMarkerLength(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty) return 0;
        if (line[0] is '-' or '+' or '*')
            return (line.Length == 1 || line[1] is ' ' or '\t') && !IsThematicBreak(line) ? 1 : 0;

        var digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits])) digits++;
        if (digits is < 1 or > 9 || digits == line.Length || line[digits] is not ('.' or ')'))
            return 0;
        return digits + 1 == line.Length || line[digits + 1] is ' ' or '\t' ? digits + 1 : 0;
    }

    private static bool IsThematicBreak(ReadOnlySpan<char> line)
    {
        if (line[0] == '+') return false;
        var markers = 0;
        foreach (var character in line)
        {
            if (character == line[0]) markers++;
            else if (character is not (' ' or '\t')) return false;
        }
        return markers >= 3;
    }

    private static int PrefixLength(ReadOnlySpan<char> line, char marker)
    {
        var index = 0;
        while (index < line.Length && line[index] == marker) index++;
        return index;
    }
}
