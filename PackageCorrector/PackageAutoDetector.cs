namespace PackageCorrector;

public enum PackageMappingMode
{
    FolderToFolder,
    FolderToDll,
    DllToFolder,
    DllToDll,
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
    public string ModeDisplay => Mode switch
    {
        PackageMappingMode.FolderToFolder => "Folder -> Folder",
        PackageMappingMode.FolderToDll => "Folder -> .dll",
        PackageMappingMode.DllToFolder => ".dll -> Folder",
        _ => ".dll -> .dll",
    };

    public bool BrokenIsDll => Mode is PackageMappingMode.DllToFolder or PackageMappingMode.DllToDll;

    public string MatchedItemKind => BrokenIsDll ? "types" : "scripts";
}

public sealed record DetectedPackageSource(
    string BrokenPath,
    IReadOnlyList<DetectedPackagePair> Candidates)
{
    public DetectedPackagePair BestMatch => Candidates[0];
}

/// <summary>
/// Discovers likely broken package sources under Assets (decompiled script folders and
/// compiled .dll files) and ranks all matching actual package candidates under
/// Library/PackageCache, Packages, or compiled .dll files.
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

    private sealed record BrokenSource(
        string Path,
        bool IsDll,
        PackageInput Input,
        FolderSignature? Folder,
        List<TypeKey>? DllTypes,
        int TotalCount);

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

    public static List<DetectedPackageSource> DetectSources(
        string unityProjectOrAssetsPath,
        Action<string>? onWarning = null)
    {
        if (!TryResolveUnityProject(unityProjectOrAssetsPath, out string projectRoot))
        {
            return [];
        }

        return DetectSourcesForProject(projectRoot, onWarning);
    }

    public static List<DetectedPackageSource> DetectSourcesForProject(
        string projectRoot,
        Action<string>? onWarning = null)
    {
        string root = TrimPath(Path.GetFullPath(projectRoot));
        var brokenSources = DiscoverBrokenSources(root, onWarning);
        var actualCandidates = DiscoverActualCandidates(root, onWarning);
        var results = new List<DetectedPackageSource>();

        foreach (BrokenSource broken in brokenSources)
        {
            var candidates = new List<DetectedPackagePair>();

            foreach (ActualCandidate actual in actualCandidates)
            {
                if (PathComparer.Equals(broken.Path, actual.Path))
                {
                    continue;
                }

                DetectedPackagePair? candidate = EvaluateCandidate(broken, actual, onWarning);
                if (candidate is not null)
                {
                    candidates.Add(candidate);
                }
            }

            if (candidates.Count == 0)
            {
                continue;
            }

            candidates.Sort(CompareCandidates);
            results.Add(new DetectedPackageSource(broken.Path, candidates));
        }

        results.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.BrokenPath, b.BrokenPath));
        return results;
    }

    /// <summary>
    /// Convenience helper returning only the #1 best match for each broken source.
    /// </summary>
    public static List<DetectedPackagePair> DetectPairs(
        string unityProjectOrAssetsPath,
        Action<string>? onWarning = null) =>
        DetectSources(unityProjectOrAssetsPath, onWarning)
            .Select(static source => source.BestMatch)
            .ToList();

    /// <summary>
    /// Convenience helper returning only the #1 best match for each broken source.
    /// </summary>
    public static List<DetectedPackagePair> DetectPairsForProject(
        string projectRoot,
        Action<string>? onWarning = null) =>
        DetectSourcesForProject(projectRoot, onWarning)
            .Select(static source => source.BestMatch)
            .ToList();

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

    private static List<BrokenSource> DiscoverBrokenSources(string projectRoot, Action<string>? onWarning)
    {
        var sources = new List<BrokenSource>();
        var seenPaths = new HashSet<string>(PathComparer);

        foreach (string folder in DiscoverBrokenFolderCandidates(projectRoot, onWarning))
        {
            string fullPath = TrimPath(Path.GetFullPath(folder));
            if (!seenPaths.Add(fullPath))
            {
                continue;
            }

            if (!PackageInput.TryResolve(fullPath, out PackageInput? input, out _) || input is null)
            {
                continue;
            }

            FolderSignature signature = ReadFolderSignature(fullPath, includeNestedDlls: false, onWarning);
            int totalCount = signature.Scripts.Count > 0
                ? signature.Scripts.Count
                : signature.MetaFileNames.Count;
            if (totalCount == 0)
            {
                continue;
            }

            sources.Add(new BrokenSource(fullPath, false, input, signature, null, totalCount));
        }

        string assets = Path.Combine(projectRoot, "Assets");
        if (Directory.Exists(assets))
        {
            foreach (string dllPath in SafeEnumerateFiles(assets, "*.dll", onWarning))
            {
                string fullPath = TrimPath(Path.GetFullPath(dllPath));
                if (!fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !seenPaths.Add(fullPath))
                {
                    continue;
                }

                if (!TryReadDllTypes(fullPath, onWarning, out List<TypeKey>? dllTypes) ||
                    dllTypes is null ||
                    dllTypes.Count == 0)
                {
                    continue;
                }

                if (!PackageInput.TryResolve(fullPath, out PackageInput? input, out _) || input is null)
                {
                    continue;
                }

                sources.Add(new BrokenSource(fullPath, true, input, null, dllTypes, dllTypes.Count));
            }
        }

        sources.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        return sources;
    }

    private static bool TryReadDllTypes(
        string dllPath,
        Action<string>? onWarning,
        out List<TypeKey>? typeKeys)
    {
        typeKeys = null;
        string metaPath = dllPath + ".meta";
        if (!File.Exists(metaPath))
        {
            return false;
        }

        try
        {
            if (GuidCorrector.ReadGuidFromMeta(metaPath) is null)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"Could not read '{metaPath}': {ex.Message}");
            return false;
        }

        List<DllTypeDefinition> types;
        try
        {
            types = DllMetadataReader.ReadTypes(dllPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            onWarning?.Invoke($"Skipping unreadable DLL '{dllPath}': {ex.Message}");
            return false;
        }

        var keys = new List<TypeKey>();
        var seen = new HashSet<TypeKey>();
        foreach (DllTypeDefinition type in types)
        {
            var key = new TypeKey(type.Namespace, type.Name);
            if (seen.Add(key))
            {
                keys.Add(key);
            }
        }

        typeKeys = keys;
        return true;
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

                FolderSignature signature = ReadFolderSignature(fullPath, includeNestedDlls: true, onWarning);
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

                if (!TryReadDllTypes(fullPath, onWarning, out List<TypeKey>? dllTypes) ||
                    dllTypes is null ||
                    !seenPaths.Add(fullPath))
                {
                    continue;
                }

                if (!PackageInput.TryResolve(fullPath, out PackageInput? input, out _) || input is null)
                {
                    continue;
                }

                var typeKeys = new HashSet<TypeKey>(dllTypes);
                candidates.Add(new ActualCandidate(fullPath, true, input, null, typeKeys));
            }
        }

        return candidates;
    }

    private static FolderSignature ReadFolderSignature(
        string folder,
        bool includeNestedDlls,
        Action<string>? onWarning)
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

        if (includeNestedDlls)
        {
            foreach (string dllPath in SafeEnumerateFiles(folder, "*.dll", onWarning))
            {
                string fullDllPath = TrimPath(Path.GetFullPath(dllPath));
                if (!fullDllPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<DllTypeDefinition> types;
                try
                {
                    types = DllMetadataReader.ReadTypes(fullDllPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
                {
                    onWarning?.Invoke($"Skipping unreadable DLL '{fullDllPath}': {ex.Message}");
                    continue;
                }

                foreach (DllTypeDefinition type in types)
                {
                    typeKeys.Add(new TypeKey(type.Namespace, type.Name));
                }
            }
        }

        return new FolderSignature(scripts, typeKeys, metaFileNames);
    }

    private static DetectedPackagePair? EvaluateCandidate(
        BrokenSource broken,
        ActualCandidate actual,
        Action<string>? onWarning)
    {
        PackageMappingMode mode = (broken.IsDll, actual.IsDll) switch
        {
            (false, false) => PackageMappingMode.FolderToFolder,
            (false, true) => PackageMappingMode.FolderToDll,
            (true, false) => PackageMappingMode.DllToFolder,
            (true, true) => PackageMappingMode.DllToDll,
        };

        HashSet<TypeKey>? actualTypeKeys = actual.IsDll ? actual.DllTypeKeys : actual.Folder?.TypeKeys;
        FolderSignature? actualFolder = actual.Folder;
        int matchCount = 0;
        int exactNamespaceMatches = 0;
        int metaOverlap = 0;
        var samples = new List<string>();
        var seenSamples = new HashSet<string>(StringComparer.Ordinal);

        void AddSample(string displayName)
        {
            if (samples.Count < 5 && seenSamples.Add(displayName))
            {
                samples.Add(displayName);
            }
        }

        if (broken.IsDll)
        {
            if (actualTypeKeys is null || broken.DllTypes is null || broken.DllTypes.Count == 0)
            {
                return null;
            }

            foreach (TypeKey key in broken.DllTypes)
            {
                if (actualTypeKeys.Contains(key))
                {
                    matchCount++;
                    exactNamespaceMatches++;
                    AddSample(key.DisplayName);
                }
            }

            if (matchCount == 0)
            {
                return null;
            }
        }
        else
        {
            FolderSignature brokenFolder = broken.Folder!;

            if (!actual.IsDll && actualFolder is not null)
            {
                foreach (string metaName in brokenFolder.MetaFileNames)
                {
                    if (actualFolder.MetaFileNames.Contains(metaName))
                    {
                        metaOverlap++;
                    }
                }
            }

            if (brokenFolder.Scripts.Count > 0)
            {
                if (actualTypeKeys is null)
                {
                    return null;
                }

                foreach (ScriptEntry entry in brokenFolder.Scripts)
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
                        AddSample(key.DisplayName);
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
                // Scriptless packages can only be paired with folders by .meta filename overlap.
                if (actual.IsDll || actualFolder is null || metaOverlap == 0)
                {
                    return null;
                }

                matchCount = metaOverlap;
                foreach (string metaName in brokenFolder.MetaFileNames)
                {
                    if (actualFolder.MetaFileNames.Contains(metaName))
                    {
                        AddSample(metaName);
                    }
                }
            }
        }

        double percentage = broken.TotalCount > 0 ? 100.0 * matchCount / broken.TotalCount : 0;

        CorrectionPlan plan;
        try
        {
            plan = CorrectionPlanner.BuildPlan(broken.Input, actual.Input);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            onWarning?.Invoke($"Could not evaluate '{broken.Path}' -> '{actual.Path}': {ex.Message}");
            return null;
        }

        if (plan.MappingCount == 0)
        {
            return null;
        }

        return new DetectedPackagePair(
            broken.Path,
            actual.Path,
            mode,
            matchCount,
            broken.TotalCount,
            percentage,
            exactNamespaceMatches,
            metaOverlap,
            samples);
    }

    private static int CompareCandidates(DetectedPackagePair a, DetectedPackagePair b)
    {
        // 1. Exact (Namespace, ClassName) overlap count, descending.
        int comparison = b.MatchCount.CompareTo(a.MatchCount);
        if (comparison != 0)
        {
            return comparison;
        }

        // 2. Coverage against the broken source's script/type count, descending.
        comparison = b.MatchPercentage.CompareTo(a.MatchPercentage);
        if (comparison != 0)
        {
            return comparison;
        }

        // 3. .meta filename overlap (secondary signal for Folder -> Folder), descending.
        comparison = b.MetaFilenameOverlap.CompareTo(a.MetaFilenameOverlap);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = b.ExactNamespaceMatchCount.CompareTo(a.ExactNamespaceMatchCount);
        if (comparison != 0)
        {
            return comparison;
        }

        return StringComparer.Ordinal.Compare(a.ActualPath, b.ActualPath);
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
