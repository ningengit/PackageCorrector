namespace PackageCorrector;

public sealed record CsTypeDeclaration(string Namespace, string Name);

/// <summary>
/// Lightweight C# source scanner that extracts top-level type declarations together with
/// their namespace. It understands block-scoped and file-scoped namespaces and ignores
/// comments, string literals, character literals, and preprocessor directives.
/// </summary>
public static class CsParser
{
    private enum ScopeKind
    {
        Namespace,
        Type,
        Other,
    }

    private readonly record struct Scope(ScopeKind Kind, string Namespace);

    public static List<CsTypeDeclaration> ParseTypes(string source)
    {
        List<string> tokens = Tokenize(source);
        var results = new List<CsTypeDeclaration>();
        var scopes = new List<Scope>();

        string? fileScopedNamespace = null;
        string? pendingNamespace = null;
        bool pendingType = false;
        string? previous = null;

        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];

            if (token == "namespace" && !InsideTypeOrOther(scopes))
            {
                int j = i + 1;
                var namespaceParts = new List<string>();
                while (j < tokens.Count && tokens[j] != "{" && tokens[j] != ";")
                {
                    if (tokens[j] != ".")
                    {
                        namespaceParts.Add(UnescapeIdentifier(tokens[j]));
                    }

                    j++;
                }

                if (j < tokens.Count && namespaceParts.Count > 0)
                {
                    string namespaceName = string.Join('.', namespaceParts);
                    if (tokens[j] == ";")
                    {
                        fileScopedNamespace = string.IsNullOrEmpty(fileScopedNamespace)
                            ? namespaceName
                            : fileScopedNamespace + "." + namespaceName;
                        i = j;
                        previous = ";";
                    }
                    else
                    {
                        pendingNamespace = namespaceName;
                        i = j - 1;
                        previous = null;
                    }

                    continue;
                }
            }

            if (IsTypeKeyword(token) &&
                !pendingType &&
                !InsideTypeOrOther(scopes) &&
                IsDeclarationContext(previous))
            {
                int j = i + 1;
                if (token == "record" &&
                    j < tokens.Count &&
                    (tokens[j] == "class" || tokens[j] == "struct"))
                {
                    j++;
                }

                if (j < tokens.Count && IsIdentifierToken(tokens[j]))
                {
                    string typeName = UnescapeIdentifier(tokens[j]);
                    results.Add(new CsTypeDeclaration(CurrentNamespace(scopes, fileScopedNamespace), typeName));
                    pendingType = true;
                    i = j;
                    previous = tokens[j];
                    continue;
                }
            }

            if (token == "{")
            {
                if (pendingNamespace is not null)
                {
                    scopes.Add(new Scope(ScopeKind.Namespace, pendingNamespace));
                    pendingNamespace = null;
                }
                else if (pendingType)
                {
                    scopes.Add(new Scope(ScopeKind.Type, string.Empty));
                    pendingType = false;
                }
                else
                {
                    scopes.Add(new Scope(ScopeKind.Other, string.Empty));
                }
            }
            else if (token == "}")
            {
                if (scopes.Count > 0)
                {
                    scopes.RemoveAt(scopes.Count - 1);
                }
            }
            else if (token == ";")
            {
                pendingType = false;
            }

            previous = token;
        }

        return results;
    }

    /// <summary>
    /// Resolves the script's primary type. Unity requires MonoBehaviour/ScriptableObject
    /// classes to live in a file with the same name, so that type is preferred. If no
    /// filename match exists, the first declared top-level type is returned as a fallback.
    /// </summary>
    public static CsTypeDeclaration? ResolveScriptType(string csPath, string source, out bool matchesFileName)
    {
        List<CsTypeDeclaration> types = ParseTypes(source);
        string fileName = Path.GetFileNameWithoutExtension(csPath);

        foreach (CsTypeDeclaration type in types)
        {
            if (string.Equals(type.Name, fileName, StringComparison.Ordinal))
            {
                matchesFileName = true;
                return type;
            }
        }

        matchesFileName = false;
        return types.Count > 0 ? types[0] : null;
    }

    private static string CurrentNamespace(List<Scope> scopes, string? fileScopedNamespace)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(fileScopedNamespace))
        {
            parts.Add(fileScopedNamespace);
        }

        foreach (Scope scope in scopes)
        {
            if (scope.Kind == ScopeKind.Namespace && scope.Namespace.Length > 0)
            {
                parts.Add(scope.Namespace);
            }
        }

        return parts.Count == 0 ? string.Empty : string.Join('.', parts);
    }

    private static bool InsideTypeOrOther(List<Scope> scopes)
    {
        foreach (Scope scope in scopes)
        {
            if (scope.Kind != ScopeKind.Namespace)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTypeKeyword(string token) =>
        token is "class" or "struct" or "interface" or "enum" or "record";

    private static bool IsDeclarationContext(string? previous) =>
        previous is null or "{" or "}" or ";" or "]" or
            "public" or "private" or "protected" or "internal" or
            "static" or "sealed" or "abstract" or "partial" or
            "unsafe" or "new" or "file" or "readonly" or "ref";

    private static string UnescapeIdentifier(string token) =>
        token.Length > 0 && token[0] == '@' ? token[1..] : token;

    private static bool IsIdentifierToken(string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        int start = token[0] == '@' ? 1 : 0;
        return start < token.Length && IsIdentifierStart(token[start]);
    }

    private static bool IsIdentifierStart(char c) =>
        c == '_' || char.IsLetter(c);

    private static bool IsIdentifierPart(char c) =>
        c == '_' || char.IsLetterOrDigit(c);

    private static List<string> Tokenize(string source)
    {
        var tokens = new List<string>();
        int i = 0;
        int length = source.Length;
        bool atLineStart = true;

        while (i < length)
        {
            char c = source[i];

            if (c == '\r' || c == '\n')
            {
                atLineStart = true;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (atLineStart && c == '#')
            {
                i = SkipToEndOfLine(source, i);
                continue;
            }

            if (c == '/' && i + 1 < length && source[i + 1] == '/')
            {
                i = SkipToEndOfLine(source, i);
                continue;
            }

            if (c == '/' && i + 1 < length && source[i + 1] == '*')
            {
                bool crossedLine = false;
                i += 2;
                while (i + 1 < length && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n' || source[i] == '\r')
                    {
                        crossedLine = true;
                    }

                    i++;
                }

                i = Math.Min(length, i + 2);
                if (crossedLine)
                {
                    atLineStart = true;
                }

                continue;
            }

            if (c == '\'')
            {
                atLineStart = false;
                i = SkipCharLiteral(source, i);
                continue;
            }

            if (c == '"' || c == '@' || c == '$')
            {
                if (TrySkipStringLiteral(source, i, out int nextIndex))
                {
                    atLineStart = false;
                    i = nextIndex;
                    continue;
                }
            }

            if (IsIdentifierStart(c) ||
                (c == '@' && i + 1 < length && IsIdentifierStart(source[i + 1])))
            {
                atLineStart = false;
                int start = i;
                if (c == '@')
                {
                    i++;
                }

                while (i < length && IsIdentifierPart(source[i]))
                {
                    i++;
                }

                tokens.Add(source[start..i]);
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                atLineStart = false;
                i++;
                while (i < length)
                {
                    char n = source[i];
                    if (char.IsLetterOrDigit(n) || n == '_')
                    {
                        i++;
                    }
                    else if (n == '.' && i + 1 < length && char.IsAsciiDigit(source[i + 1]))
                    {
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }

                continue;
            }

            atLineStart = false;
            if (c is '{' or '}' or ';' or '[' or ']' or ':' or ',' or '(' or ')' or '<' or '>' or '.' or '=')
            {
                tokens.Add(c.ToString());
            }

            i++;
        }

        return tokens;
    }

    private static int SkipToEndOfLine(string source, int index)
    {
        int i = index;
        while (i < source.Length && source[i] != '\n' && source[i] != '\r')
        {
            i++;
        }

        return i;
    }

    private static int SkipCharLiteral(string source, int index)
    {
        int i = index + 1;
        while (i < source.Length)
        {
            char c = source[i];
            if (c == '\\')
            {
                i = Math.Min(source.Length, i + 2);
                continue;
            }

            if (c == '\'')
            {
                return i + 1;
            }

            if (c == '\n' || c == '\r')
            {
                return i;
            }

            i++;
        }

        return i;
    }

    private static bool TrySkipStringLiteral(string source, int index, out int nextIndex)
    {
        nextIndex = index;
        int length = source.Length;
        int j = index;
        bool verbatim = false;

        while (j < length && (source[j] == '$' || source[j] == '@'))
        {
            if (source[j] == '@')
            {
                verbatim = true;
            }

            j++;
        }

        if (j >= length || source[j] != '"')
        {
            return false;
        }

        int quoteCount = 0;
        int q = j;
        while (q < length && source[q] == '"')
        {
            quoteCount++;
            q++;
        }

        if (quoteCount >= 3)
        {
            // Raw string literal: ends at the next run of the same number of quotes.
            int i = q;
            while (i < length)
            {
                if (source[i] == '"')
                {
                    int run = 0;
                    while (i + run < length && source[i + run] == '"')
                    {
                        run++;
                    }

                    if (run >= quoteCount)
                    {
                        nextIndex = i + quoteCount;
                        return true;
                    }

                    i += run;
                }
                else
                {
                    i++;
                }
            }

            nextIndex = length;
            return true;
        }

        int start = j + 1;
        if (!verbatim)
        {
            int i = start;
            while (i < length)
            {
                char c = source[i];
                if (c == '\\')
                {
                    i = Math.Min(length, i + 2);
                    continue;
                }

                if (c == '"')
                {
                    nextIndex = i + 1;
                    return true;
                }

                if (c == '\n' || c == '\r')
                {
                    nextIndex = i;
                    return true;
                }

                i++;
            }

            nextIndex = length;
            return true;
        }

        int v = start;
        while (v < length)
        {
            if (source[v] == '"')
            {
                if (v + 1 < length && source[v + 1] == '"')
                {
                    v += 2;
                    continue;
                }

                nextIndex = v + 1;
                return true;
            }

            v++;
        }

        nextIndex = length;
        return true;
    }
}
