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
    IReadOnlyList<string> SampleMatchedTypes,
    bool IsShaderPair = false)
{
    public string ModeDisplay => Mode switch
    {
        PackageMappingMode.FolderToFolder => "Folder -> Folder",
        PackageMappingMode.FolderToDll => "Folder -> .dll",
        PackageMappingMode.DllToFolder => ".dll -> Folder",
        _ => ".dll -> .dll",
    };

    public bool BrokenIsDll => Mode is PackageMappingMode.DllToFolder or PackageMappingMode.DllToDll;

    public string MatchedItemKind => IsShaderPair ? "shaders" : BrokenIsDll ? "types" : "scripts";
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

    private sealed record ShaderEntry(string ShaderName, bool IsDummy);

    private sealed record ShaderFolderInfo(
        List<ShaderEntry> Entries,
        HashSet<string> Names,
        bool HasDummy)
    {
        public int Count => Entries.Count;
    }

    private sealed record AssetsShaderFolders(
        List<string> BrokenDirectories,
        List<string> ActualDirectories);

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
        int TotalCount,
        ShaderFolderInfo? Shaders = null);

    private sealed record ActualCandidate(
        string Path,
        bool IsDll,
        PackageInput Input,
        FolderSignature? Folder,
        HashSet<TypeKey>? DllTypeKeys,
        ShaderFolderInfo? Shaders = null,
        bool AssetsShaderOnly = false);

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
        AssetsShaderFolders shaderFolders = DiscoverAssetsShaderFolders(root, onWarning);
        var brokenSources = DiscoverBrokenSources(root, shaderFolders, onWarning);
        var actualCandidates = DiscoverActualCandidates(root, shaderFolders, onWarning);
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

                DetectedPackagePair? candidate;
                if (broken.Shaders is not null)
                {
                    if (actual.IsDll || actual.Shaders is null || actual.Shaders.Count == 0)
                    {
                        continue;
                    }

                    candidate = EvaluateShaderCandidate(broken, actual, onWarning);
                }
                else
                {
                    if (actual.AssetsShaderOnly)
                    {
                        continue;
                    }

                    candidate = EvaluateCandidate(broken, actual, onWarning);
                }

                if (candidate is not null)
                {
                    candidates.Add(candidate);
                }
            }

            if (candidates.Count == 0)
            {
                continue;
            }

            if (broken.Shaders is not null && candidates.Count > 1)
            {
                // A shared Assets/Shader folder can contain dummy shaders from several packages.
                // When no single actual candidate covers every shader in the folder, score
                // coverage against each candidate's matched shader count instead.
                int bestMatchCount = candidates.Max(static candidate => candidate.MatchCount);
                if (bestMatchCount < broken.TotalCount)
                {
                    for (int index = 0; index < candidates.Count; index++)
                    {
                        candidates[index] = candidates[index] with
                        {
                            TotalScripts = candidates[index].MatchCount,
                            MatchPercentage = 100.0,
                        };
                    }
                }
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

    private static List<BrokenSource> DiscoverBrokenSources(
        string projectRoot,
        AssetsShaderFolders shaderFolders,
        Action<string>? onWarning)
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

        foreach (string directory in shaderFolders.BrokenDirectories)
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

            // Broken shader folders are directories that directly contain dummy-exported .shader files.
            ShaderFolderInfo shaders = ReadShaderFolderInfo(
                fullPath,
                recursive: false,
                excludeDummy: false,
                onWarning);
            if (!shaders.HasDummy || shaders.Count == 0)
            {
                continue;
            }

            sources.Add(new BrokenSource(
                fullPath,
                false,
                input,
                null,
                null,
                shaders.Count,
                shaders));
        }

        sources.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        return sources;
    }

    private static AssetsShaderFolders DiscoverAssetsShaderFolders(string projectRoot, Action<string>? onWarning)
    {
        string assets = Path.Combine(projectRoot, "Assets");
        if (!Directory.Exists(assets))
        {
            return new AssetsShaderFolders([], []);
        }

        var brokenDirectories = new HashSet<string>(PathComparer);
        var dummyDirectories = new HashSet<string>(PathComparer);
        var realDirectories = new HashSet<string>(PathComparer);

        foreach (string shaderPath in SafeEnumerateFiles(assets, "*.shader", onWarning))
        {
            string fullPath = TrimPath(Path.GetFullPath(shaderPath));
            if (!fullPath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            string fullDirectory = TrimPath(Path.GetFullPath(directory));
            ShaderInfo info;
            try
            {
                info = ShaderParser.Parse(File.ReadAllText(fullPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onWarning?.Invoke($"Could not read '{fullPath}': {ex.Message}");
                continue;
            }

            if (info.IsDummyExport)
            {
                brokenDirectories.Add(fullDirectory);
                dummyDirectories.Add(fullDirectory);
            }
            else if (!string.IsNullOrEmpty(info.ShaderName))
            {
                realDirectories.Add(fullDirectory);
            }
        }

        // A folder containing dummy shaders is a broken source, never an actual shader target.
        realDirectories.ExceptWith(dummyDirectories);

        // Collapse nested real shader folders to their topmost shader root to avoid duplicate candidates.
        var actualDirectories = new List<string>();
        foreach (string directory in realDirectories
                     .OrderBy(static path => path.Length)
                     .ThenBy(static path => path, StringComparer.Ordinal))
        {
            if (actualDirectories.Any(existing => IsSameOrUnder(directory, existing)))
            {
                continue;
            }

            actualDirectories.RemoveAll(existing => IsSameOrUnder(existing, directory));
            actualDirectories.Add(directory);
        }

        actualDirectories.Sort(StringComparer.Ordinal);
        var brokenList = brokenDirectories.OrderBy(static path => path, StringComparer.Ordinal).ToList();
        return new AssetsShaderFolders(brokenList, actualDirectories);
    }

    private static ShaderFolderInfo ReadShaderFolderInfo(
        string folder,
        bool recursive,
        bool excludeDummy,
        Action<string>? onWarning)
    {
        var entries = new List<ShaderEntry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool hasDummy = false;

        IEnumerable<string> shaderPaths = recursive
            ? SafeEnumerateFiles(folder, "*.shader", onWarning)
            : SafeEnumerateTopLevelFiles(folder, "*.shader", onWarning);

        foreach (string shaderPath in shaderPaths)
        {
            string fullPath = TrimPath(Path.GetFullPath(shaderPath));
            if (!fullPath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string metaPath = fullPath + ".meta";
            if (!File.Exists(metaPath))
            {
                continue;
            }

            try
            {
                if (GuidCorrector.ReadGuidFromMeta(metaPath) is null)
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onWarning?.Invoke($"Could not read '{metaPath}': {ex.Message}");
                continue;
            }

            ShaderInfo info;
            try
            {
                info = ShaderParser.Parse(File.ReadAllText(fullPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onWarning?.Invoke($"Could not read '{fullPath}': {ex.Message}");
                continue;
            }

            if (info.IsDummyExport)
            {
                hasDummy = true;
                if (excludeDummy)
                {
                    continue;
                }
            }

            if (string.IsNullOrEmpty(info.ShaderName))
            {
                continue;
            }

            entries.Add(new ShaderEntry(info.ShaderName, info.IsDummyExport));
            names.Add(info.ShaderName);
        }

        entries.Sort(static (a, b) =>
        {
            int comparison = StringComparer.Ordinal.Compare(a.ShaderName, b.ShaderName);
            return comparison != 0 ? comparison : a.IsDummy.CompareTo(b.IsDummy);
        });

        return new ShaderFolderInfo(entries, names, hasDummy);
    }

    private static IEnumerable<string> SafeEnumerateTopLevelFiles(
        string directory,
        string pattern,
        Action<string>? onWarning)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"Could not access '{directory}': {ex.Message}");
            yield break;
        }

        foreach (string file in files)
        {
            yield return file;
        }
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

    private static List<ActualCandidate> DiscoverActualCandidates(
        string projectRoot,
        AssetsShaderFolders shaderFolders,
        Action<string>? onWarning)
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
                ShaderFolderInfo shaders = ReadShaderFolderInfo(
                    fullPath,
                    recursive: true,
                    excludeDummy: false,
                    onWarning);
                candidates.Add(new ActualCandidate(fullPath, false, input, signature, null, shaders));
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

        // Non-dummy shader folders under Assets are actual candidates only for broken dummy-shader folders.
        foreach (string directory in shaderFolders.ActualDirectories)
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

            ShaderFolderInfo shaders = ReadShaderFolderInfo(
                fullPath,
                recursive: true,
                excludeDummy: true,
                onWarning);
            if (shaders.Count == 0)
            {
                continue;
            }

            candidates.Add(new ActualCandidate(fullPath, false, input, null, null, shaders, AssetsShaderOnly: true));
        }

        return candidates;
    }

    private static DetectedPackagePair? EvaluateShaderCandidate(
        BrokenSource broken,
        ActualCandidate actual,
        Action<string>? onWarning)
    {
        ShaderFolderInfo brokenShaders = broken.Shaders!;
        ShaderFolderInfo actualShaders = actual.Shaders!;
        if (actual.IsDll || brokenShaders.Count == 0 || actualShaders.Count == 0)
        {
            return null;
        }

        int matchCount = 0;
        var samples = new List<string>();
        var seenSamples = new HashSet<string>(StringComparer.Ordinal);
        foreach (ShaderEntry entry in brokenShaders.Entries)
        {
            if (!actualShaders.Names.Contains(entry.ShaderName))
            {
                continue;
            }

            matchCount++;
            if (samples.Count < 5)
            {
                string display = $"Shader \"{entry.ShaderName}\"";
                if (seenSamples.Add(display))
                {
                    samples.Add(display);
                }
            }
        }

        if (matchCount == 0)
        {
            return null;
        }

        int denominator = broken.TotalCount;
        double percentage = denominator > 0 ? 100.0 * matchCount / denominator : 0;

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
            PackageMappingMode.FolderToFolder,
            matchCount,
            denominator,
            percentage,
            matchCount,
            0,
            samples,
            IsShaderPair: true);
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
