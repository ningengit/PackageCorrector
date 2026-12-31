using System.Text;

namespace PackageCorrector;

public sealed record ShaderInfo(string? ShaderName, bool IsDummyExport);

/// <summary>
/// Lightweight AOT-safe parser for the header of Unity ShaderLab (.shader) files.
/// Reads only the top-level Shader "Name" declaration and the AssetRipper dummy marker.
/// </summary>
public static class ShaderParser
{
    private const string DummyExportMarker = "//DummyShaderTextExporter";

    public static ShaderInfo Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        string? shaderName = ParseShaderName(content);
        bool isDummy = content.Contains(DummyExportMarker, StringComparison.Ordinal);
        return new ShaderInfo(shaderName, isDummy);
    }

    public static ShaderInfo ParseFile(string path) => Parse(File.ReadAllText(path));

    private static string? ParseShaderName(string content)
    {
        int index = SkipTrivia(content, 0);
        if (index >= content.Length)
        {
            return null;
        }

        if (!TryMatchShaderKeyword(content, index, out int afterKeyword))
        {
            return null;
        }

        index = SkipTrivia(content, afterKeyword);
        if (index >= content.Length || content[index] != '"')
        {
            return null;
        }

        return ReadQuotedString(content, index + 1);
    }

    private static bool TryMatchShaderKeyword(string content, int index, out int afterKeyword)
    {
        afterKeyword = index;
        const string keyword = "Shader";
        if (index + keyword.Length > content.Length ||
            !content.AsSpan(index, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int next = index + keyword.Length;
        if (next < content.Length && IsIdentifierPart(content[next]))
        {
            return false;
        }

        afterKeyword = next;
        return true;
    }

    private static bool IsIdentifierPart(char value) =>
        char.IsLetterOrDigit(value) || value == '_';

    private static string? ReadQuotedString(string content, int startIndex)
    {
        var builder = new StringBuilder();
        for (int i = startIndex; i < content.Length; i++)
        {
            char c = content[i];
            if (c == '"')
            {
                return builder.Length == 0 ? null : builder.ToString();
            }

            if (c is '\r' or '\n')
            {
                return null;
            }

            if (c == '\\' && i + 1 < content.Length)
            {
                i++;
                builder.Append(content[i]);
                continue;
            }

            builder.Append(c);
        }

        return null;
    }

    private static int SkipTrivia(string content, int index)
    {
        while (index < content.Length)
        {
            char c = content[index];
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                index++;
                continue;
            }

            if (c == '/' && index + 1 < content.Length)
            {
                char next = content[index + 1];
                if (next == '/')
                {
                    index += 2;
                    while (index < content.Length && content[index] is not ('\r' or '\n'))
                    {
                        index++;
                    }

                    continue;
                }

                if (next == '*')
                {
                    index += 2;
                    while (index + 1 < content.Length &&
                           !(content[index] == '*' && content[index + 1] == '/'))
                    {
                        index++;
                    }

                    index = index + 1 < content.Length ? index + 2 : content.Length;
                    continue;
                }
            }

            break;
        }

        return index;
    }
}
