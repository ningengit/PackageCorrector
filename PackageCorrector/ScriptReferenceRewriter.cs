using System.Globalization;
using System.Text;

namespace PackageCorrector;

/// <summary>
/// Rewrites Unity YAML script references of the form
/// <c>{fileID: 11500000, guid: &lt;guid&gt;, type: 3}</c>.
/// Only the fileID and guid values are replaced; all surrounding whitespace,
/// delimiters, and the trailing <c>, type: 3}</c> remain byte-for-byte intact.
/// </summary>
public static class ScriptReferenceRewriter
{
    internal static Dictionary<int, Dictionary<string, ScriptReferenceRule>> BuildLookup(
        IEnumerable<ScriptReferenceRule> rules)
    {
        var lookup = new Dictionary<int, Dictionary<string, ScriptReferenceRule>>();

        foreach (ScriptReferenceRule rule in rules)
        {
            if (!lookup.TryGetValue(rule.OldFileId, out Dictionary<string, ScriptReferenceRule>? byGuid))
            {
                byGuid = new Dictionary<string, ScriptReferenceRule>(StringComparer.OrdinalIgnoreCase);
                lookup[rule.OldFileId] = byGuid;
            }

            byGuid.TryAdd(rule.OldGuid, rule);
        }

        return lookup;
    }

    public static string Rewrite(string content, IEnumerable<ScriptReferenceRule> rules, out int replacementCount) =>
        Rewrite(content, BuildLookup(rules), out replacementCount);

    internal static string Rewrite(
        string content,
        Dictionary<int, Dictionary<string, ScriptReferenceRule>> lookup,
        out int replacementCount)
    {
        replacementCount = 0;
        if (lookup.Count == 0 || content.Length == 0)
        {
            return content;
        }

        ReadOnlySpan<char> span = content.AsSpan();
        int cursor = 0;
        int searchFrom = 0;
        StringBuilder? builder = null;

        while (searchFrom < span.Length)
        {
            int relativeIndex = span[searchFrom..].IndexOf('{');
            if (relativeIndex < 0)
            {
                break;
            }

            int openBrace = searchFrom + relativeIndex;
            if (TryParseScriptReference(
                span,
                openBrace,
                out int fileIdStart,
                out int fileIdEnd,
                out int oldFileId,
                out int guidStart,
                out int guidEnd) &&
                lookup.TryGetValue(oldFileId, out Dictionary<string, ScriptReferenceRule>? byGuid) &&
                byGuid.TryGetValue(content.Substring(guidStart, guidEnd - guidStart), out ScriptReferenceRule? rule))
            {
                builder ??= new StringBuilder(content.Length);
                builder.Append(span[cursor..openBrace]);
                builder.Append(span[openBrace..fileIdStart]);
                builder.Append(rule.NewFileId.ToString(CultureInfo.InvariantCulture));
                builder.Append(span[fileIdEnd..guidStart]);
                builder.Append(rule.NewGuid);
                cursor = guidEnd;
                searchFrom = guidEnd;
                replacementCount++;
                continue;
            }

            searchFrom = openBrace + 1;
        }

        if (builder is null)
        {
            return content;
        }

        builder.Append(span[cursor..]);
        return builder.ToString();
    }

    private static bool TryParseScriptReference(
        ReadOnlySpan<char> span,
        int openBrace,
        out int fileIdStart,
        out int fileIdEnd,
        out int oldFileId,
        out int guidStart,
        out int guidEnd)
    {
        fileIdStart = 0;
        fileIdEnd = 0;
        oldFileId = 0;
        guidStart = 0;
        guidEnd = 0;

        int i = openBrace + 1;
        i = SkipWhitespace(span, i);

        if (!MatchesLiteral(span, i, "fileID"))
        {
            return false;
        }

        i += "fileID".Length;
        i = SkipWhitespace(span, i);
        if (i >= span.Length || span[i] != ':')
        {
            return false;
        }

        i++;
        i = SkipWhitespace(span, i);

        fileIdStart = i;
        if (i < span.Length && span[i] == '-')
        {
            i++;
        }

        int digitsStart = i;
        while (i < span.Length && char.IsAsciiDigit(span[i]))
        {
            i++;
        }

        if (i == digitsStart)
        {
            return false;
        }

        fileIdEnd = i;
        if (!int.TryParse(
            span[fileIdStart..fileIdEnd],
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out oldFileId))
        {
            return false;
        }

        i = SkipWhitespace(span, i);
        if (i >= span.Length || span[i] != ',')
        {
            return false;
        }

        i++;
        i = SkipWhitespace(span, i);

        if (!MatchesLiteral(span, i, "guid"))
        {
            return false;
        }

        i += "guid".Length;
        i = SkipWhitespace(span, i);
        if (i >= span.Length || span[i] != ':')
        {
            return false;
        }

        i++;
        i = SkipWhitespace(span, i);

        guidStart = i;
        if (i + 32 > span.Length)
        {
            return false;
        }

        for (int j = 0; j < 32; j++)
        {
            if (!char.IsAsciiHexDigit(span[i + j]))
            {
                return false;
            }
        }

        i += 32;
        if (i < span.Length && char.IsAsciiHexDigit(span[i]))
        {
            return false;
        }

        guidEnd = i;
        return true;
    }

    private static int SkipWhitespace(ReadOnlySpan<char> span, int index)
    {
        int i = index;
        while (i < span.Length && char.IsWhiteSpace(span[i]))
        {
            i++;
        }

        return i;
    }

    private static bool MatchesLiteral(ReadOnlySpan<char> span, int index, string literal) =>
        index + literal.Length <= span.Length &&
        span.Slice(index, literal.Length).SequenceEqual(literal);
}
