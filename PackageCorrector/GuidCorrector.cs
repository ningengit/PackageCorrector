using System.Buffers;
using System.Text;

namespace PackageCorrector;

public sealed record GuidMapping(string FileName, string IncorrectGuid, string CorrectGuid);

public sealed record CorrectionResult(int MappingsFound, int FilesScanned, int FilesModified, int ReplacementsMade);

public static class GuidCorrector
{
    private const string GuidPrefix = "guid:";
    private const int BinaryProbeSize = 4096;

    public static string? ReadGuidFromMeta(string metaPath)
    {
        foreach (string line in File.ReadLines(metaPath))
        {
            if (line.StartsWith(GuidPrefix, StringComparison.Ordinal))
            {
                string guid = line[GuidPrefix.Length..].Trim();
                return guid.Length > 0 ? guid : null;
            }
        }

        return null;
    }

    public static Dictionary<string, string> BuildGuidMap(
        string incorrectPackagePath,
        string correctPackagePath,
        Action<GuidMapping>? onMapped = null)
    {
        var incorrectMetaFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string metaPath in Directory.EnumerateFiles(incorrectPackagePath, "*.meta", SearchOption.AllDirectories))
        {
            string? guid = ReadGuidFromMeta(metaPath);
            if (guid is not null)
            {
                incorrectMetaFiles[Path.GetFileName(metaPath)] = guid;
            }
        }

        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string metaPath in Directory.EnumerateFiles(correctPackagePath, "*.meta", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(metaPath);
            if (!incorrectMetaFiles.TryGetValue(fileName, out string? incorrectGuid))
            {
                continue;
            }

            string? correctGuid = ReadGuidFromMeta(metaPath);
            if (correctGuid is null || string.Equals(incorrectGuid, correctGuid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            guidMap[incorrectGuid] = correctGuid;
            onMapped?.Invoke(new GuidMapping(fileName, incorrectGuid, correctGuid));
        }

        return guidMap;
    }

    public static bool IsLikelyBinaryFile(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> buffer = stackalloc byte[BinaryProbeSize];
        int bytesRead = stream.Read(buffer);
        return buffer[..bytesRead].IndexOf((byte)0) >= 0;
    }

    public static CorrectionResult CorrectProject(
        string unityAssetsPath,
        IReadOnlyDictionary<string, string> guidMap,
        bool dryRun = false,
        Action<string>? onFileCorrected = null)
    {
        if (guidMap.Count == 0)
        {
            return new CorrectionResult(0, 0, 0, 0);
        }

        var lookupDict = new Dictionary<string, string>(guidMap, StringComparer.OrdinalIgnoreCase);
        var lookup = lookupDict.GetAlternateLookup<ReadOnlySpan<char>>();
        var searchValues = SearchValues.Create(lookupDict.Keys.ToArray(), StringComparison.OrdinalIgnoreCase);
        int[] keyLengths = [.. lookupDict.Keys.Select(static k => k.Length).Distinct().OrderDescending()];

        int filesScanned = 0;
        int filesModified = 0;
        int totalReplacements = 0;

        Parallel.ForEach(
            Directory.EnumerateFiles(unityAssetsPath, "*", SearchOption.AllDirectories),
            filePath =>
            {
                Interlocked.Increment(ref filesScanned);

                if (IsLikelyBinaryFile(filePath))
                {
                    return;
                }

                // Latin1 maps bytes 0x00-0xFF 1:1 to chars without BOM sniffing, preserving UTF-8 multi-byte sequences, BOMs, and line endings.
                byte[] rawBytes = File.ReadAllBytes(filePath);
                string content = Encoding.Latin1.GetString(rawBytes);
                string updated = ReplaceGuids(content, searchValues, lookup, keyLengths, out int replacements);

                if (replacements == 0)
                {
                    return;
                }

                if (!dryRun)
                {
                    File.WriteAllBytes(filePath, Encoding.Latin1.GetBytes(updated));
                }

                Interlocked.Increment(ref filesModified);
                Interlocked.Add(ref totalReplacements, replacements);
                onFileCorrected?.Invoke(filePath);
            });

        return new CorrectionResult(guidMap.Count, filesScanned, filesModified, totalReplacements);
    }

    public static string ReplaceGuids(
        string content,
        SearchValues<string> searchValues,
        Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> lookup,
        int[] keyLengths,
        out int replacementCount)
    {
        ReadOnlySpan<char> span = content.AsSpan();
        int cursor = 0;
        replacementCount = 0;
        StringBuilder? builder = null;

        while (cursor < span.Length)
        {
            int relativeIndex = span[cursor..].IndexOfAny(searchValues);
            if (relativeIndex < 0)
            {
                break;
            }

            int absoluteIndex = cursor + relativeIndex;
            string? replacement = null;
            int matchedLength = 0;

            foreach (int length in keyLengths)
            {
                if (absoluteIndex + length <= span.Length &&
                    lookup.TryGetValue(span.Slice(absoluteIndex, length), out string? value))
                {
                    replacement = value;
                    matchedLength = length;
                    break;
                }
            }

            if (replacement is not null)
            {
                builder ??= new StringBuilder(content.Length);
                builder.Append(span[cursor..absoluteIndex]);
                builder.Append(replacement);
                cursor = absoluteIndex + matchedLength;
                replacementCount++;
            }
            else
            {
                builder?.Append(span[cursor..(absoluteIndex + 1)]);
                cursor = absoluteIndex + 1;
            }
        }

        if (builder is null)
        {
            return content;
        }

        builder.Append(span[cursor..]);
        return builder.ToString();
    }
}
