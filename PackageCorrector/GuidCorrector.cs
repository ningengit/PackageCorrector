using System.Buffers;
using System.Text;

namespace PackageCorrector;

public sealed record GuidMapping(string RelativePath, string IncorrectGuid, string CorrectGuid);

public sealed record CorrectionResult(
    int MappingsFound,
    int FilesScanned,
    int FilesModified,
    int ReplacementsMade,
    int FilesSkippedWithErrors);

public static class GuidCorrector
{
    private const string GuidPrefix = "guid:";
    private const int BinaryProbeSize = 4096;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    internal sealed record MetaEntry(string RelativePath, string FileName, string Guid);

    public static string? ReadGuidFromMeta(string metaPath)
    {
        foreach (string line in File.ReadLines(metaPath))
        {
            if (line.StartsWith(GuidPrefix, StringComparison.Ordinal))
            {
                string guid = line[GuidPrefix.Length..].Trim();
                return IsValidGuid(guid) ? guid : null;
            }
        }

        return null;
    }

    public static Dictionary<string, string> BuildGuidMap(
        string incorrectPackagePath,
        string correctPackagePath,
        Action<GuidMapping>? onMapped = null,
        Action<string>? onWarning = null)
    {
        List<MetaEntry> incorrectEntries = ReadMetaEntries(incorrectPackagePath, onWarning);
        List<MetaEntry> correctEntries = ReadMetaEntries(correctPackagePath, onWarning);

        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var incorrectByRelPath = new Dictionary<string, MetaEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (MetaEntry entry in incorrectEntries)
        {
            incorrectByRelPath[entry.RelativePath] = entry;
        }

        var unmatchedCorrect = new List<MetaEntry>();

        // Pass 1: Match by exact relative path (handles duplicate filenames in different subfolders)
        foreach (MetaEntry correct in correctEntries)
        {
            if (incorrectByRelPath.Remove(correct.RelativePath, out MetaEntry? incorrect))
            {
                TryAddMapping(guidMap, correct.RelativePath, incorrect.Guid, correct.Guid, onMapped, onWarning);
            }
            else
            {
                unmatchedCorrect.Add(correct);
            }
        }

        // Pass 2: Fallback to bare filename only when unique on both sides
        Dictionary<string, List<MetaEntry>> unmatchedIncorrectByName = GroupByFileName(incorrectByRelPath.Values);
        Dictionary<string, List<MetaEntry>> unmatchedCorrectByName = GroupByFileName(unmatchedCorrect);

        foreach (var (fileName, correctGroup) in unmatchedCorrectByName)
        {
            if (!unmatchedIncorrectByName.TryGetValue(fileName, out List<MetaEntry>? incorrectGroup))
            {
                continue;
            }

            if (incorrectGroup.Count > 1 || correctGroup.Count > 1)
            {
                onWarning?.Invoke(
                    $"Skipped ambiguous filename '{fileName}' ({incorrectGroup.Count} in decompiled package, {correctGroup.Count} in actual package).");
                continue;
            }

            MetaEntry incorrect = incorrectGroup[0];
            MetaEntry correct = correctGroup[0];
            TryAddMapping(guidMap, correct.RelativePath, incorrect.Guid, correct.Guid, onMapped, onWarning);
        }

        return guidMap;
    }

    public static CorrectionResult CorrectProject(
        string unityAssetsPath,
        IReadOnlyDictionary<string, string> guidMap,
        bool dryRun = false,
        IEnumerable<string>? excludedDirectories = null,
        Action<string>? onFileCorrected = null,
        Action<string, string>? onError = null) =>
        CorrectProject(
            unityAssetsPath,
            new CorrectionPlan(guidMap, []),
            dryRun,
            excludedDirectories,
            onFileCorrected,
            onError);

    public static CorrectionResult CorrectProject(
        string unityAssetsPath,
        CorrectionPlan plan,
        bool dryRun = false,
        IEnumerable<string>? excludedPaths = null,
        Action<string>? onFileCorrected = null,
        Action<string, string>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.GuidMap.Count == 0 && plan.ScriptRules.Count == 0)
        {
            return new CorrectionResult(0, 0, 0, 0, 0);
        }

        var excludedPrefixList = new List<string>();
        var excludedFiles = new HashSet<string>(StringComparer.FromComparison(PathComparison));

        if (excludedPaths is not null)
        {
            foreach (string excludedPath in excludedPaths)
            {
                if (string.IsNullOrWhiteSpace(excludedPath))
                {
                    continue;
                }

                string fullPath = Path.GetFullPath(excludedPath);
                if (Directory.Exists(fullPath))
                {
                    excludedPrefixList.Add(NormalizeDirectoryPrefix(fullPath));
                }
                else if (File.Exists(fullPath))
                {
                    excludedFiles.Add(fullPath);
                }
                else
                {
                    excludedPrefixList.Add(NormalizeDirectoryPrefix(fullPath));
                }
            }
        }

        string[] excludedPrefixes = excludedPrefixList
            .Distinct(StringComparer.FromComparison(PathComparison))
            .ToArray();

        Dictionary<string, string>? lookupDict = null;
        SearchValues<string>? searchValues = null;
        Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> lookup = default;
        int[] keyLengths = [];

        if (plan.GuidMap.Count > 0)
        {
            lookupDict = new Dictionary<string, string>(plan.GuidMap, StringComparer.OrdinalIgnoreCase);
            lookup = lookupDict.GetAlternateLookup<ReadOnlySpan<char>>();
            searchValues = SearchValues.Create(lookupDict.Keys.ToArray(), StringComparison.OrdinalIgnoreCase);
            keyLengths = [.. lookupDict.Keys.Select(static k => k.Length).Distinct().OrderDescending()];
        }

        Dictionary<int, Dictionary<string, ScriptReferenceRule>>? scriptLookup = plan.ScriptRules.Count > 0
            ? ScriptReferenceRewriter.BuildLookup(plan.ScriptRules)
            : null;

        int filesScanned = 0;
        int filesModified = 0;
        int totalReplacements = 0;
        int filesSkippedWithErrors = 0;

        IEnumerable<string> files = EnumerateFilesSafe(
            unityAssetsPath,
            excludedPrefixes,
            (path, message) =>
            {
                Interlocked.Increment(ref filesSkippedWithErrors);
                onError?.Invoke(path, message);
            });

        Parallel.ForEach(
            files,
            filePath =>
            {
                if (excludedFiles.Count > 0 && excludedFiles.Contains(Path.GetFullPath(filePath)))
                {
                    return;
                }

                Interlocked.Increment(ref filesScanned);

                try
                {
                    byte[]? rawBytes = ReadTextBytesOrNullIfBinary(filePath);
                    if (rawBytes is null)
                    {
                        return;
                    }

                    // Latin1 maps bytes 0x00-0xFF 1:1 to chars without BOM sniffing,
                    // preserving UTF-8 multi-byte sequences, BOMs, and line endings.
                    string content = Encoding.Latin1.GetString(rawBytes);
                    string updated = content;
                    int replacements = 0;

                    if (scriptLookup is not null)
                    {
                        updated = ScriptReferenceRewriter.Rewrite(updated, scriptLookup, out int scriptReplacements);
                        replacements += scriptReplacements;
                    }

                    if (lookupDict is not null)
                    {
                        updated = ReplaceGuids(updated, searchValues!, lookup, keyLengths, out int guidReplacements);
                        replacements += guidReplacements;
                    }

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
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref filesSkippedWithErrors);
                    onError?.Invoke(filePath, ex.Message);
                }
            });

        return new CorrectionResult(plan.MappingCount, filesScanned, filesModified, totalReplacements, filesSkippedWithErrors);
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

    private static bool IsValidGuid(ReadOnlySpan<char> guid)
    {
        if (guid.Length != 32)
        {
            return false;
        }

        foreach (char c in guid)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    internal static List<MetaEntry> ReadMetaEntries(string rootPath, Action<string>? onWarning)
    {
        var entries = new List<MetaEntry>();

        foreach (string metaPath in EnumerateFilesSafe(
            rootPath,
            [],
            (path, message) => onWarning?.Invoke($"Could not access '{path}': {message}"),
            "*.meta"))
        {
            try
            {
                string? guid = ReadGuidFromMeta(metaPath);
                if (guid is null)
                {
                    continue;
                }

                string relativePath = Path.GetRelativePath(rootPath, metaPath).Replace('\\', '/');
                entries.Add(new MetaEntry(relativePath, Path.GetFileName(metaPath), guid));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onWarning?.Invoke($"Could not read '{metaPath}': {ex.Message}");
            }
        }

        return entries;
    }

    private static Dictionary<string, List<MetaEntry>> GroupByFileName(IEnumerable<MetaEntry> entries)
    {
        var grouped = new Dictionary<string, List<MetaEntry>>(StringComparer.OrdinalIgnoreCase);

        foreach (MetaEntry entry in entries)
        {
            if (!grouped.TryGetValue(entry.FileName, out List<MetaEntry>? list))
            {
                list = [];
                grouped[entry.FileName] = list;
            }

            list.Add(entry);
        }

        return grouped;
    }

    internal static void TryAddMapping(
        Dictionary<string, string> guidMap,
        string relativePath,
        string incorrectGuid,
        string correctGuid,
        Action<GuidMapping>? onMapped,
        Action<string>? onWarning)
    {
        if (string.Equals(incorrectGuid, correctGuid, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (guidMap.TryGetValue(incorrectGuid, out string? existingTarget))
        {
            if (!string.Equals(existingTarget, correctGuid, StringComparison.OrdinalIgnoreCase))
            {
                onWarning?.Invoke(
                    $"Conflicting GUID mapping for {incorrectGuid} ({relativePath}): already mapped to {existingTarget}, skipping {correctGuid}.");
            }
            return;
        }

        guidMap[incorrectGuid] = correctGuid;
        onMapped?.Invoke(new GuidMapping(relativePath, incorrectGuid, correctGuid));
    }

    private static byte[]? ReadTextBytesOrNullIfBinary(string filePath)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: BinaryProbeSize,
            FileOptions.SequentialScan);

        long fileLength = stream.Length;
        if (fileLength == 0)
        {
            return null;
        }

        int probeSize = (int)Math.Min(BinaryProbeSize, fileLength);
        byte[] probeBuffer = new byte[probeSize];
        int probeRead = ReadUpTo(stream, probeBuffer, 0, probeSize);

        if (probeRead == 0 || probeBuffer.AsSpan(0, probeRead).IndexOf((byte)0) >= 0)
        {
            return null;
        }

        if (fileLength <= BinaryProbeSize)
        {
            return probeRead == probeBuffer.Length ? probeBuffer : probeBuffer[..probeRead];
        }

        if (fileLength > Array.MaxLength)
        {
            throw new IOException($"File exceeds maximum in-memory size ({fileLength:N0} bytes).");
        }

        byte[] result = new byte[(int)fileLength];
        Buffer.BlockCopy(probeBuffer, 0, result, 0, probeRead);

        int totalRead = probeRead + ReadUpTo(stream, result, probeRead, result.Length - probeRead);
        if (totalRead < result.Length)
        {
            return result[..totalRead];
        }

        int extraByte = stream.ReadByte();
        if (extraByte == -1)
        {
            return result;
        }

        using var ms = new MemoryStream(result.Length + BinaryProbeSize);
        ms.Write(result, 0, result.Length);
        ms.WriteByte((byte)extraByte);
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int offset, int count)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int read = stream.Read(buffer, offset + totalRead, count - totalRead);
            if (read == 0)
            {
                break;
            }
            totalRead += read;
        }
        return totalRead;
    }

    internal static IEnumerable<string> EnumerateFilesSafe(
        string rootPath,
        string[] excludedDirPrefixes,
        Action<string, string>? onError,
        string searchPattern = "*")
    {
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(Path.GetFullPath(rootPath));

        while (pendingDirs.Count > 0)
        {
            string currentDir = pendingDirs.Pop();

            if (IsDirectoryExcluded(currentDir, excludedDirPrefixes))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir, searchPattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onError?.Invoke(currentDir, ex.Message);
                continue;
            }

            foreach (string file in files)
            {
                yield return file;
            }

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly))
                {
                    if (!IsDirectoryExcluded(subDir, excludedDirPrefixes))
                    {
                        pendingDirs.Push(subDir);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onError?.Invoke(currentDir, ex.Message);
            }
        }
    }

    private static string NormalizeDirectoryPrefix(string dirPath) =>
        Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        + Path.DirectorySeparatorChar;

    private static bool IsDirectoryExcluded(string dirPath, string[] excludedDirPrefixes)
    {
        if (excludedDirPrefixes.Length == 0)
        {
            return false;
        }

        string normalizedDir = NormalizeDirectoryPrefix(dirPath);
        foreach (string excludedPrefix in excludedDirPrefixes)
        {
            if (normalizedDir.StartsWith(excludedPrefix, PathComparison))
            {
                return true;
            }
        }

        return false;
    }
}
