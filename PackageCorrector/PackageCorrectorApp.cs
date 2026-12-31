using System.Diagnostics;

namespace PackageCorrector;

public static class PackageCorrectorApp
{
    public static int Run(string[] args)
    {
        if (args.Any(static a => a is "-h" or "--help"))
        {
            PrintUsage();
            return 0;
        }

        bool dryRun = false;
        var positionalArgs = new List<string>(3);

        foreach (string arg in args)
        {
            if (arg == "--dry-run")
            {
                dryRun = true;
            }
            else
            {
                positionalArgs.Add(arg);
            }
        }

        string incorrectPackagePath;
        string correctPackagePath;
        string unityAssetsPath;

        if (positionalArgs.Count == 0)
        {
            incorrectPackagePath = NormalizePath(PromptForPath(
                "Give the path to the Incorrect GUIDs (the decompiled package folder, or a .dll file), usually '/Assets/Scripts/[Package]':"));
            correctPackagePath = NormalizePath(PromptForPath(
                "Give the path to the actual package (the package folder, or a .dll file), usually '/Library/PackageCache/[Package]':"));
            unityAssetsPath = NormalizePath(PromptForPath(
                "Give the path to the Unity project's 'Assets' folder '/Assets':"));
        }
        else if (positionalArgs.Count == 3)
        {
            incorrectPackagePath = NormalizePath(positionalArgs[0]);
            correctPackagePath = NormalizePath(positionalArgs[1]);
            unityAssetsPath = NormalizePath(positionalArgs[2]);
        }
        else
        {
            Console.Error.WriteLine("Error: Expected either 0 arguments (interactive mode) or 3 paths.");
            PrintUsage();
            return 1;
        }

        if (!TryResolvePackage("Decompiled package path", incorrectPackagePath, out PackageInput? incorrect) ||
            !TryResolvePackage("Actual package path", correctPackagePath, out PackageInput? correct) ||
            !ValidateDirectory("Unity Assets path", unityAssetsPath))
        {
            return 1;
        }

        Console.WriteLine("Building mapping rules...");

        CorrectionPlan plan;
        try
        {
            plan = CorrectionPlanner.BuildPlan(
                incorrect,
                correct,
                mapping => Console.WriteLine($"Mapped: {mapping.IncorrectGuid} -> {mapping.CorrectGuid} ({mapping.RelativePath})"),
                warning => Console.Error.WriteLine($"Warning: {warning}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        if (plan.MappingCount == 0)
        {
            Console.WriteLine("No mappings found.");
            return 0;
        }

        Console.WriteLine();
        Console.WriteLine(dryRun
            ? "Scanning Unity project files (dry run)..."
            : "Processing Unity project files...");

        var excludedPaths = new List<string> { incorrect.Path, correct.Path };
        if (incorrect.IsDll)
        {
            excludedPaths.Add(incorrect.Path + ".meta");
        }

        if (correct.IsDll)
        {
            excludedPaths.Add(correct.Path + ".meta");
        }

        var consoleLock = new object();
        var stopwatch = Stopwatch.StartNew();

        CorrectionResult result = GuidCorrector.CorrectProject(
            unityAssetsPath,
            plan,
            dryRun,
            excludedPaths: excludedPaths,
            onFileCorrected: filePath =>
            {
                string prefix = dryRun ? "[Dry Run] Would correct:" : "Corrected:";
                lock (consoleLock)
                {
                    Console.WriteLine($"{prefix} {filePath}");
                }
            },
            onError: (filePath, message) =>
            {
                lock (consoleLock)
                {
                    Console.Error.WriteLine($"Error (skipped): {filePath} — {message}");
                }
            });

        stopwatch.Stop();

        Console.WriteLine();
        Console.WriteLine(dryRun
            ? $"Dry run complete in {stopwatch.Elapsed.TotalSeconds:F2}s."
            : $"Done in {stopwatch.Elapsed.TotalSeconds:F2}s!");
        Console.WriteLine($"Mappings found: {result.MappingsFound}");
        Console.WriteLine($"Files scanned:  {result.FilesScanned}");
        Console.WriteLine($"Files {(dryRun ? "matched" : "modified")}: {result.FilesModified}");
        Console.WriteLine($"Replacements:   {result.ReplacementsMade}");

        if (result.FilesSkippedWithErrors > 0)
        {
            Console.Error.WriteLine($"Files skipped due to errors: {result.FilesSkippedWithErrors}");
            return 2;
        }

        return 0;
    }

    private static bool TryResolvePackage(string label, string path, out PackageInput input)
    {
        if (PackageInput.TryResolve(path, out PackageInput? resolved, out string? error) && resolved is not null)
        {
            input = resolved;
            return true;
        }

        Console.Error.WriteLine($"Error: {label}: {error}");
        input = null!;
        return false;
    }

    private static string PromptForPath(string prompt)
    {
        Console.WriteLine(prompt);
        return NormalizePath(Console.ReadLine());
    }

    private static string NormalizePath(string? path) =>
        (path ?? string.Empty).Trim().TrimStart('\uFEFF').Trim('"', '\'');

    private static bool ValidateDirectory(string label, string path)
    {
        if (path.Length > 0 && Directory.Exists(path))
        {
            return true;
        }

        Console.Error.WriteLine($"Error: {label} does not exist or is not a directory: '{path}'");
        return false;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  PackageCorrector");
        Console.WriteLine("  PackageCorrector <decompiledPackagePath|dllPath> <actualPackagePath|dllPath> <unityAssetsPath> [--dry-run]");
        Console.WriteLine();
        Console.WriteLine("Paths:");
        Console.WriteLine("  decompiledPackagePath  Decompiled package folder or a managed .dll file.");
        Console.WriteLine("  actualPackagePath      Actual package folder or a managed .dll file.");
        Console.WriteLine("                         A .dll file requires a sibling <name>.dll.meta with a 32-char hex GUID.");
        Console.WriteLine("  unityAssetsPath        The Unity project's 'Assets' folder (must be a directory).");
        Console.WriteLine();
        Console.WriteLine("Modes:");
        Console.WriteLine("  Folder -> Folder       Match *.meta files by relative path, then unique filename.");
        Console.WriteLine("  .dll -> .dll           Map the decompiled DLL GUID directly to the actual DLL GUID.");
        Console.WriteLine("  Folder -> .dll         Rewrite CS script references (fileID 11500000) to Unity DLL script fileIDs.");
        Console.WriteLine("  .dll -> Folder         Rewrite Unity DLL script references back to CS script references.");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --dry-run    Report which files would be modified without writing changes.");
        Console.WriteLine("  -h, --help   Show this help message.");
    }
}
