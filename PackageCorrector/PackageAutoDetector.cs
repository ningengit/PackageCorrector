namespace PackageCorrector;

public enum PackageMappingMode
{
    FolderToFolder,
    FolderToDll,
}

public sealed record DetectedPackagePair(
    string BrokenPath,
    string ActualPath,
    PackageMappingMode Mode,
    int MatchCount,
    int TotalScripts,
    double MatchPercentage,
    int ExactNamespaceMatchCount,
    int MetaFilenameOverlap,
    IReadOnlyList<string> SampleMatchedTypes)
{
    public string ModeDisplay => Mode == PackageMappingMode.FolderToFolder
        ? "Folder -> Folder"
        : "Folder -> .dll";
}

/// <summary>
/// Discovers likely decompiled package folders under Assets and matches them against
/// real packages under Library/PackageCache, Packages, or compiled .dll files.
/// </summary>
public static class PackageAutoDetector
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer = StringComparer.FromComparison(PathComparison);

    private readonly record struct TypeKey(string Namespace, string Name)
    {
        public static TypeKey From(CsTypeDeclaration type) => new(type.Namespace, type.Name);

        public string DisplayName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
    }

    private sealed record ScriptEntry(CsTypeDeclaration? Type);

    private sealed record FolderSignature(
        List<ScriptEntry> Scripts,
        HashSet<TypeKey> TypeKeys,
        HashSet<string> MetaFileNames);

    private sealed record ActualCandidate(
        string Path,
        bool IsDll,
        PackageInput Input,
        FolderSignature? Folder,
        HashSet<TypeKey>? DllTypeKeys);

    public static string? ResolveUnityProjectPath(string path) =>
        TryResolveUnityProject(path, out string projectRoot) ? projectRoot : null;

    public static bool TryResolveUnityProject(string path, out string projectRoot)
    {
        projectRoot = string.Empty;
        string normalized = (path ?? string.Empty).Trim().TrimStart('\uFEFF').Trim('"', '\'');
        if (normalized.Length == 0)
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(normalized);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            return false;
        }

        string? current = TrimPath(fullPath);
        while (!string.IsNullOrEmpty(current))
        {
            if (IsUnityProject(current))
            {
                projectRoot = current;
                return true;
            }

            DirectoryInfo? parent = Directory.GetParent(current);
            if (parent is null || PathComparer.Equals(parent.FullName, current))
            {
                break;
            }

            current = TrimPath(parent.FullName);
        }

        return false;
    }

    public static List<DetectedPackagePair> DetectPairs(string unityProjectOrAssetsPath, Action<string>? onWarning = null)
    {
        if (!TryResolveUnityProject(unityProjectOrAssetsPath, out string projectRoot))
        {
            return [];
        }

        return DetectPairsForProject(projectRoot, onWarning);
    }

    public static List<DetectedPackagePair> DetectPairsForProject(string projectRoot, Action<string>? onWarning = null)
    {
        string root = TrimPath(Path.GetFullPath(projectRoot));
        var brokenFolders = DiscoverBrokenFolderCandidates(root, onWarning);
        var actualCandidates = DiscoverActualCandidates(root, onWarning);
        var results = new List<DetectedPackagePair>();

        foreach (string brokenFolder in brokenFolders)
        {
            if (!PackageInput.TryResolve(brokenFolder, out PackageInput? brokenInput, out _) || brokenInput is null)
            {
                continue;
            }

            FolderSignature brokenSignature = ReadFolderSignature(brokenFolder, onWarning);
            DetectedPackagePair? best = null;

            foreach (ActualCandidate actual in actualCandidates)
            {
                if (PathComparer.Equals(brokenFolder, actual.Path))
                {
                    continue;
                }

                DetectedPackagePair? candidate = EvaluatePair(
                    brokenInput,
                    brokenFolder,
                    brokenSignature,
                    actual,
                    onWarning);

                if (candidate is not null && IsBetter(candidate, best))
                {
                    best = candidate;
                }
            }

            if (best is not null)
            {
                results.Add(best);
            }
        }

        results.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.BrokenPath, b.BrokenPath));
        return results;
    }

    private static bool IsUnityProject(string directory) =>
        Directory.Exists(Path.Combine(directory, "Assets")) &&
        (Directory.Exists(Path.Combine(directory, "ProjectSettings")) ||
         Directory.Exists(Path.Combine(directory, "Library")));

    private static List<string> DiscoverBrokenFolderCandidates(string projectRoot, Action<string>? onWarning)
    {
        string assets = Path.Combine(projectRoot, "Assets");
        var roots = new List<string>();
        if (!Directory.Exists(assets))
        {
            return roots;
        }

        string pluginsFolder = Path.Combine(assets, "Plugins");
        string scriptsFolder = Path.Combine(assets, "Scripts");

        if (Directory.Exists(scriptsFolder))
        {
            var scriptChildren = new List<string>();
            foreach (string child in SafeGetDirectories(scriptsFolder, onWarning))
            {
                if (ContainsAnyFile(child, "*.cs", onWarning) || ContainsAnyFile(child, "*.asmdef", onWarning))
                {
                    scriptChildren.Add(child);
                }
            }

            foreach (string child in scriptChildren)
            {
                AddBrokenRoot(roots, child);
            }

            if (scriptChildren.Count == 0 &&
                (ContainsAnyFile(scriptsFolder, "*.cs", onWarning) || ContainsAnyFile(scriptsFolder, "*.asmdef", onWarning)))
            {
                AddBrokenRoot(roots, scriptsFolder);
            }
        }

        foreach (string asmdef in SafeEnumerateFiles(assets, "*.asmdef", onWarning))
        {
            string? directory = Path.GetDirectoryName(asmdef);
            if (directory is null || IsSameOrUnder(directory, pluginsFolder))
            {
                continue;
            }

            AddBrokenRoot(roots, directory);
        }

        foreach (string topLevel in SafeGetDirectories(assets, onWarning))
        {
            string name = Path.GetFileName(TrimPath(topLevel));
            if (name.Equals("Scripts", PathComparison) || name.Equals("Plugins", PathComparison))
            {
                continue;
            }

            if (ContainsAnyFile(topLevel, "*.cs", onWarning) || ContainsAnyFile(topLevel, "*.asmdef", onWarning))
            {
                AddBrokenRoot(roots, topLevel);
            }
        }

        return roots;
    }

    private static List<ActualCandidate> DiscoverActualCandidates(string projectRoot, Action<string>? onWarning)
    {
        var candidates = new List<ActualCandidate>();
        var seenPaths = new HashSet<string>(PathComparer);

        string packageCache = Path.Combine(projectRoot, "Library", "PackageCache");
        string packages = Path.Combine(projectRoot, "Packages");
        foreach (string root in new[] { packageCache, packages })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (string directory in SafeGetDirectories(root, onWarning))
            {
                string fullPath = TrimPath(Path.GetFullPath(directory));
                if (!seenPaths.Add(fullPath))
                {
                    continue;
                }

                if (!PackageInput.TryResolve(fullPath, out PackageInput? input, out _) || input is null)
                {
                    continue;
                }

                FolderSignature signature = ReadFolderSignature(fullPath, onWarning);
                candidates.Add(new ActualCandidate(fullPath, false, input, signature, null));
            }
        }

        string assets = Path.Combine(projectRoot, "Assets");
        string scriptAssemblies = Path.Combine(projectRoot, "Library", "ScriptAssemblies");
        foreach (string root in new[] { assets, packages, packageCache })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (string dllPath in SafeEnumerateFiles(root, "*.dll", onWarning))
            {
                string fullPath = TrimPath(Path.GetFullPath(dllPath));
                if (!fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    IsSameOrUnder(fullPath, scriptAssemblies))
                {
                    continue;
                }

                string metaPath = fullPath + ".meta";
                if (!File.Exists(metaPath))
                {
                    continue;
                }

                string? guid;
                try
                {
                    guid = GuidCorrector.ReadGuidFromMeta(metaPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    onWarning?.Invoke($"Could not read '{metaPath}': {ex.Message}");
                    continue;
                }

                if (guid is null || !seenPaths.Add(fullPath))
                {
                    continue;
                }

                List<DllTypeDefinition> types;
                try
                {
                    types = DllMetadataReader.ReadTypes(fullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
                {
                    onWarning?.Invoke($"Skipping unreadable DLL '{fullPath}': {ex.Message}");
                    continue;
                }

                if (!PackageInput.TryResolve(fullPath, out PackageInput? input, out _) || input is null)
                {
                    continue;
                }

                var typeKeys = new HashSet<TypeKey>();
                foreach (DllTypeDefinition type in types)
                {
                    typeKeys.Add(new TypeKey(type.Namespace, type.Name));
                }

                candidates.Add(new ActualCandidate(fullPath, true, input, null, typeKeys));
            }
        }

        return candidates;
    }

    private static FolderSignature ReadFolderSignature(string folder, Action<string>? onWarning)
    {
        var scripts = new List<ScriptEntry>();
        var typeKeys = new HashSet<TypeKey>();
        var metaFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string metaPath in SafeEnumerateFiles(folder, "*.meta", onWarning))
        {
            metaFileNames.Add(Path.GetFileName(metaPath));

            if (!metaPath.EndsWith(".cs.meta", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string csPath = metaPath[..^".meta".Length];
            if (!File.Exists(csPath))
            {
                continue;
            }

            string? guid;
            try
            {
                guid = GuidCorrector.ReadGuidFromMeta(metaPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onWarning?.Invoke($"Could not read '{metaPath}': {ex.Message}");
                continue;
            }

            if (guid is null)
            {
                continue;
            }

            CsTypeDeclaration? type = null;
            try
            {
                string source = File.ReadAllText(csPath);
                type = CsParser.ResolveScriptType(csPath, source, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onWarning?.Invoke($"Could not read '{csPath}': {ex.Message}");
            }

            scripts.Add(new ScriptEntry(type));
            if (type is not null)
            {
                typeKeys.Add(TypeKey.From(type));
            }
        }

        return new FolderSignature(scripts, typeKeys, metaFileNames);
    }

    private static DetectedPackagePair? EvaluatePair(
        PackageInput brokenInput,
        string brokenPath,
        FolderSignature brokenSignature,
        ActualCandidate actual,
        Action<string>? onWarning)
    {
        PackageMappingMode mode = actual.IsDll ? PackageMappingMode.FolderToDll : PackageMappingMode.FolderToFolder;
        int totalScripts = brokenSignature.Scripts.Count;
        int matchCount = 0;
        int exactNamespaceMatches = 0;
        int metaOverlap = 0;
        var samples = new List<string>();

        if (!actual.IsDll && actual.Folder is not null)
        {
            foreach (string metaName in brokenSignature.MetaFileNames)
            {
                if (actual.Folder.MetaFileNames.Contains(metaName))
                {
                    metaOverlap++;
                }
            }
        }

        if (totalScripts > 0)
        {
            HashSet<TypeKey>? actualTypeKeys = actual.IsDll ? actual.DllTypeKeys : actual.Folder?.TypeKeys;
            if (actualTypeKeys is null)
            {
                return null;
            }

            var seenSamples = new HashSet<string>(StringComparer.Ordinal);
            foreach (ScriptEntry entry in brokenSignature.Scripts)
            {
                if (entry.Type is null)
                {
                    continue;
                }

                TypeKey key = TypeKey.From(entry.Type);
                if (actualTypeKeys.Contains(key))
                {
                    matchCount++;
                    exactNamespaceMatches++;
                    string displayName = key.DisplayName;
                    if (samples.Count < 5 && seenSamples.Add(displayName))
                    {
                        samples.Add(displayName);
                    }
                }
            }

            if (matchCount == 0)
            {
                // No shared namespace+class type: reject even if bare filenames or
                // namespaces individually happen to collide (e.g. System.Object vs UnityEngine.Object).
                return null;
            }
        }
        else
        {
            // Scriptless packages can only be paired by .meta filename overlap as a secondary signal.
            if (actual.IsDll || actual.Folder is null || metaOverlap == 0)
            {
                return null;
            }

            matchCount = metaOverlap;
            totalScripts = brokenSignature.MetaFileNames.Count;
            foreach (string metaName in brokenSignature.MetaFileNames)
            {
                if (samples.Count < 5 && actual.Folder.MetaFileNames.Contains(metaName))
                {
                    samples.Add(metaName);
                }
            }
        }

        double percentage = totalScripts > 0 ? 100.0 * matchCount / totalScripts : 0;

        CorrectionPlan plan;
        try
        {
            plan = CorrectionPlanner.BuildPlan(brokenInput, actual.Input);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            onWarning?.Invoke($"Could not evaluate '{brokenPath}' -> '{actual.Path}': {ex.Message}");
            return null;
        }

        if (plan.MappingCount == 0)
        {
            return null;
        }

        return new DetectedPackagePair(
            brokenPath,
            actual.Path,
            mode,
            matchCount,
            totalScripts,
            percentage,
            exactNamespaceMatches,
            metaOverlap,
            samples);
    }

    private static bool IsBetter(DetectedPackagePair candidate, DetectedPackagePair? current)
    {
        if (current is null)
        {
            return true;
        }

        if (candidate.MatchCount != current.MatchCount)
        {
            return candidate.MatchCount > current.MatchCount;
        }

        if (candidate.MatchPercentage != current.MatchPercentage)
        {
            return candidate.MatchPercentage > current.MatchPercentage;
        }

        if (candidate.ExactNamespaceMatchCount != current.ExactNamespaceMatchCount)
        {
            return candidate.ExactNamespaceMatchCount > current.ExactNamespaceMatchCount;
        }

        if (candidate.MetaFilenameOverlap != current.MetaFilenameOverlap)
        {
            return candidate.MetaFilenameOverlap > current.MetaFilenameOverlap;
        }

        return StringComparer.Ordinal.Compare(candidate.ActualPath, current.ActualPath) < 0;
    }

    private static void AddBrokenRoot(List<string> roots, string path)
    {
        string fullPath = TrimPath(Path.GetFullPath(path));

        foreach (string existing in roots)
        {
            if (PathComparer.Equals(existing, fullPath) || IsSameOrUnder(fullPath, existing))
            {
                return;
            }
        }

        roots.RemoveAll(existing => IsSameOrUnder(existing, fullPath));
        roots.Add(fullPath);
    }

    private static IEnumerable<string> SafeGetDirectories(string root, Action<string>? onWarning)
    {
        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"Could not access '{root}': {ex.Message}");
            yield break;
        }

        foreach (string directory in directories)
        {
            yield return directory;
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root, string pattern, Action<string>? onWarning) =>
        GuidCorrector.EnumerateFilesSafe(
            root,
            [],
            (path, message) => onWarning?.Invoke($"Could not access '{path}': {message}"),
            pattern);

    private static bool ContainsAnyFile(string directory, string pattern, Action<string>? onWarning)
    {
        foreach (string _ in SafeEnumerateFiles(directory, pattern, onWarning))
        {
            return true;
        }

        return false;
    }

    private static string TrimPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(fullPath);
        return fullPath.Length > (root?.Length ?? 0)
            ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : fullPath;
    }

    private static bool IsSameOrUnder(string path, string directory)
    {
        string normalizedPath = TrimPath(path);
        string normalizedDirectory = TrimPath(directory);
        if (PathComparer.Equals(normalizedPath, normalizedDirectory))
        {
            return true;
        }

        return normalizedPath.StartsWith(
            normalizedDirectory + Path.DirectorySeparatorChar,
            PathComparison);
    }
}
