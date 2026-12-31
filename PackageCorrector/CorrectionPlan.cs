namespace PackageCorrector;

/// <summary>
/// Rewrites a Unity YAML script reference body from one (fileID, guid) pair to another.
/// Formatting around the values is preserved by the rewriter.
/// </summary>
public sealed record ScriptReferenceRule(int OldFileId, string OldGuid, int NewFileId, string NewGuid);

/// <summary>
/// A complete correction plan: plain GUID replacements plus optional script-reference rewrites.
/// </summary>
public sealed record CorrectionPlan(
    IReadOnlyDictionary<string, string> GuidMap,
    IReadOnlyList<ScriptReferenceRule> ScriptRules,
    int SkippedScriptCount = 0,
    int ShaderNameMatchCount = 0)
{
    public int MappingCount => GuidMap.Count + ScriptRules.Count;

    public static CorrectionPlan Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        []);
}
