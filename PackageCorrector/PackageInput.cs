namespace PackageCorrector;

/// <summary>
/// Resolved package input: either a directory or a managed .dll whose sibling
/// &lt;name&gt;.dll.meta provides the package GUID.
/// </summary>
public sealed record PackageInput(string Path, bool IsDll, string? Guid)
{
    public static bool TryResolve(string path, out PackageInput? input, out string? error)
    {
        input = null;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Path is empty.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid path '{path}': {ex.Message}";
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            input = new PackageInput(fullPath, false, null);
            return true;
        }

        if (!File.Exists(fullPath))
        {
            error = fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? $"DLL file does not exist: '{path}'"
                : $"Path does not exist or is not a directory: '{path}'";
            return false;
        }

        if (!fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Path is not a directory or .dll file: '{path}'";
            return false;
        }

        string metaPath = fullPath + ".meta";
        if (!File.Exists(metaPath))
        {
            error = $"Missing sibling .dll.meta file for '{path}': '{metaPath}'";
            return false;
        }

        string? guid;
        try
        {
            guid = GuidCorrector.ReadGuidFromMeta(metaPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not read .dll.meta file '{metaPath}': {ex.Message}";
            return false;
        }

        if (guid is null)
        {
            error = $"Invalid or missing 32-character hex GUID in .dll.meta file: '{metaPath}'";
            return false;
        }

        input = new PackageInput(fullPath, true, guid);
        return true;
    }
}
