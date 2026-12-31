using System.Globalization;

namespace PackageCorrector;

/// <summary>
/// Builds correction plans for folder/file combinations:
/// Folder -> Folder, .dll -> .dll, Folder (.cs) -> .dll, and .dll -> Folder (.cs).
/// </summary>
public static class CorrectionPlanner
{
    private sealed record ScriptSource(string CsPath, string RelativePath, string Guid);

    public static CorrectionPlan BuildPlan(
        PackageInput incorrect,
        PackageInput correct,
        Action<GuidMapping>? onMapped = null,
        Action<string>? onWarning = null)
    {
        if (incorrect.IsDll && correct.IsDll)
        {
            return BuildDllToDll(incorrect, correct, onMapped, onWarning);
        }

        if (!incorrect.IsDll && correct.IsDll)
        {
            return BuildFolderToDll(incorrect, correct, onMapped, onWarning);
        }

        if (incorrect.IsDll && !correct.IsDll)
        {
            return BuildDllToFolder(incorrect, correct, onMapped, onWarning);
        }

        Dictionary<string, string> guidMap = GuidCorrector.BuildGuidMap(
            incorrect.Path,
            correct.Path,
            onMapped,
            onWarning);
        return new CorrectionPlan(guidMap, []);
    }

    private static CorrectionPlan BuildDllToDll(
        PackageInput incorrect,
        PackageInput correct,
        Action<GuidMapping>? onMapped,
        Action<string>? onWarning)
    {
        string incorrectGuid = RequireDllGuid(incorrect);
        string correctGuid = RequireDllGuid(correct);

        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        GuidCorrector.TryAddMapping(
            guidMap,
            Path.GetFileName(correct.Path),
            incorrectGuid,
            correctGuid,
            onMapped,
            onWarning);

        return new CorrectionPlan(guidMap, []);
    }

    private static CorrectionPlan BuildFolderToDll(
        PackageInput incorrect,
        PackageInput correct,
        Action<GuidMapping>? onMapped,
        Action<string>? onWarning)
    {
        string dllGuid = RequireDllGuid(correct);
        List<DllTypeDefinition> dllTypes = DllMetadataReader.ReadTypes(correct.Path);
        List<ScriptSource> scripts = ReadFolderScripts(incorrect.Path, onWarning);

        var rules = new List<ScriptReferenceRule>();
        var ruleIndex = new Dictionary<string, ScriptReferenceRule>(StringComparer.OrdinalIgnoreCase);

        foreach (ScriptSource script in scripts)
        {
            CsTypeDeclaration? csType = ReadScriptType(script, onWarning);
            if (csType is null)
            {
                continue;
            }

            DllTypeDefinition? match = MatchDllType(csType, dllTypes, script.RelativePath, onWarning);
            if (match is null)
            {
                continue;
            }

            int correctFileId = UnityFileId.ComputeDllFileId(match.Namespace, match.Name);
            var rule = new ScriptReferenceRule(
                UnityFileId.ScriptFileId,
                script.Guid,
                correctFileId,
                dllGuid);

            AddScriptRule(rules, ruleIndex, rule, script.RelativePath, onMapped, onWarning);
        }

        return new CorrectionPlan(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), rules);
    }

    private static CorrectionPlan BuildDllToFolder(
        PackageInput incorrect,
        PackageInput correct,
        Action<GuidMapping>? onMapped,
        Action<string>? onWarning)
    {
        string dllGuid = RequireDllGuid(incorrect);
        List<DllTypeDefinition> dllTypes = DllMetadataReader.ReadTypes(incorrect.Path);
        List<ScriptSource> scripts = ReadFolderScripts(correct.Path, onWarning);

        var rules = new List<ScriptReferenceRule>();
        var ruleIndex = new Dictionary<string, ScriptReferenceRule>(StringComparer.OrdinalIgnoreCase);

        foreach (ScriptSource script in scripts)
        {
            CsTypeDeclaration? csType = ReadScriptType(script, onWarning);
            if (csType is null)
            {
                continue;
            }

            DllTypeDefinition? match = MatchDllType(csType, dllTypes, script.RelativePath, onWarning);
            if (match is null)
            {
                continue;
            }

            int incorrectFileId = UnityFileId.ComputeDllFileId(match.Namespace, match.Name);
            var rule = new ScriptReferenceRule(
                incorrectFileId,
                dllGuid,
                UnityFileId.ScriptFileId,
                script.Guid);

            AddScriptRule(rules, ruleIndex, rule, script.RelativePath, onMapped, onWarning);
        }

        return new CorrectionPlan(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), rules);
    }

    private static string RequireDllGuid(PackageInput input) =>
        input.Guid ?? throw new InvalidOperationException($"No GUID was resolved for DLL '{input.Path}'.");

    private static List<ScriptSource> ReadFolderScripts(string rootPath, Action<string>? onWarning)
    {
        var scripts = new List<ScriptSource>();

        foreach (string metaPath in GuidCorrector.EnumerateFilesSafe(
            rootPath,
            [],
            (path, message) => onWarning?.Invoke($"Could not access '{path}': {message}"),
            "*.meta"))
        {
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

            string relativePath = Path.GetRelativePath(rootPath, csPath).Replace('\\', '/');
            scripts.Add(new ScriptSource(csPath, relativePath, guid));
        }

        return scripts;
    }

    private static CsTypeDeclaration? ReadScriptType(ScriptSource script, Action<string>? onWarning)
    {
        string source;
        try
        {
            source = File.ReadAllText(script.CsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"Could not read '{script.CsPath}': {ex.Message}");
            return null;
        }

        CsTypeDeclaration? type = CsParser.ResolveScriptType(script.CsPath, source, out bool matchesFileName);
        if (type is null)
        {
            onWarning?.Invoke($"No class/struct/interface/enum declaration found in '{script.RelativePath}'; skipping.");
            return null;
        }

        if (!matchesFileName)
        {
            onWarning?.Invoke(
                $"Type '{type.Name}' in '{script.RelativePath}' does not match the file name (Unity prefers matching names); using it as the script's primary type.");
        }

        return type;
    }

    private static DllTypeDefinition? MatchDllType(
        CsTypeDeclaration csType,
        List<DllTypeDefinition> dllTypes,
        string scriptPath,
        Action<string>? onWarning)
    {
        foreach (DllTypeDefinition type in dllTypes)
        {
            if (string.Equals(type.Namespace, csType.Namespace, StringComparison.Ordinal) &&
                string.Equals(type.Name, csType.Name, StringComparison.Ordinal))
            {
                return type;
            }
        }

        DllTypeDefinition? match = null;
        int matchCount = 0;
        foreach (DllTypeDefinition type in dllTypes)
        {
            if (string.Equals(type.Name, csType.Name, StringComparison.Ordinal))
            {
                match = type;
                matchCount++;
            }
        }

        if (matchCount == 1)
        {
            return match;
        }

        if (matchCount > 1)
        {
            onWarning?.Invoke(
                $"Ambiguous DLL type name '{csType.Name}' while matching '{scriptPath}' ({matchCount} namespaces); skipping.");
        }
        else
        {
            string fullName = csType.Namespace.Length == 0 ? csType.Name : csType.Namespace + "." + csType.Name;
            onWarning?.Invoke($"No matching type in the DLL for '{fullName}' ('{scriptPath}'); skipping.");
        }

        return null;
    }

    private static void AddScriptRule(
        List<ScriptReferenceRule> rules,
        Dictionary<string, ScriptReferenceRule> ruleIndex,
        ScriptReferenceRule rule,
        string relativePath,
        Action<GuidMapping>? onMapped,
        Action<string>? onWarning)
    {
        if (rule.OldFileId == rule.NewFileId &&
            string.Equals(rule.OldGuid, rule.NewGuid, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string key = rule.OldFileId.ToString(CultureInfo.InvariantCulture) + ":" + rule.OldGuid;
        if (ruleIndex.TryGetValue(key, out ScriptReferenceRule? existing))
        {
            if (existing.NewFileId != rule.NewFileId ||
                !string.Equals(existing.NewGuid, rule.NewGuid, StringComparison.OrdinalIgnoreCase))
            {
                onWarning?.Invoke(
                    $"Conflicting script mapping for fileID {rule.OldFileId}, guid {rule.OldGuid} ({relativePath}): " +
                    $"already mapped to fileID {existing.NewFileId}, guid {existing.NewGuid}; skipping.");
            }

            return;
        }

        ruleIndex[key] = rule;
        rules.Add(rule);
        onMapped?.Invoke(new GuidMapping(relativePath, rule.OldGuid, rule.NewGuid));
    }
}
