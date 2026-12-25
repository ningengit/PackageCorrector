using System.Diagnostics;
using PackageCorrector;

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
    incorrectPackagePath = PromptForPath(
        "Give the path to the Incorrect GUIDs (the decompiled package folder), usually '/Assets/Scripts/[Package]':");
    correctPackagePath = PromptForPath(
        "Give the path to the actual package, usually '/Library/PackageCache/[Package]':");
    unityAssetsPath = PromptForPath(
        "Give the path to the Unity project's 'Assets' folder '/Assets':");
}
else if (positionalArgs.Count == 3)
{
    incorrectPackagePath = NormalizePath(positionalArgs[0]);
    correctPackagePath = NormalizePath(positionalArgs[1]);
    unityAssetsPath = NormalizePath(positionalArgs[2]);
}
else
{
    Console.Error.WriteLine("Error: Expected either 0 arguments (interactive mode) or 3 directory paths.");
    PrintUsage();
    return 1;
}

if (!ValidateDirectory("Decompiled package path", incorrectPackagePath) ||
    !ValidateDirectory("Actual package path", correctPackagePath) ||
    !ValidateDirectory("Unity Assets path", unityAssetsPath))
{
    return 1;
}

Console.WriteLine("Building GUID map...");

Dictionary<string, string> guidMap = GuidCorrector.BuildGuidMap(
    incorrectPackagePath,
    correctPackagePath,
    mapping => Console.WriteLine($"Mapped: {mapping.IncorrectGuid} -> {mapping.CorrectGuid} ({mapping.RelativePath})"),
    warning => Console.Error.WriteLine($"Warning: {warning}"));

if (guidMap.Count == 0)
{
    Console.WriteLine("No GUID mappings found.");
    return 0;
}

Console.WriteLine();
Console.WriteLine(dryRun
    ? "Scanning Unity project files (dry run)..."
    : "Processing Unity project files...");

var consoleLock = new object();
var stopwatch = Stopwatch.StartNew();

CorrectionResult result = GuidCorrector.CorrectProject(
    unityAssetsPath,
    guidMap,
    dryRun,
    excludedDirectories: [incorrectPackagePath, correctPackagePath],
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

static string PromptForPath(string prompt)
{
    Console.WriteLine(prompt);
    return NormalizePath(Console.ReadLine());
}

static string NormalizePath(string? path) =>
    (path ?? string.Empty).Trim().TrimStart('\uFEFF').Trim('"', '\'');

static bool ValidateDirectory(string label, string path)
{
    if (path.Length > 0 && Directory.Exists(path))
    {
        return true;
    }

    Console.Error.WriteLine($"Error: {label} does not exist or is not a directory: '{path}'");
    return false;
}

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  PackageCorrector");
    Console.WriteLine("  PackageCorrector <decompiledPackagePath> <actualPackagePath> <unityAssetsPath> [--dry-run]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  --dry-run    Report which files would be modified without writing changes.");
    Console.WriteLine("  -h, --help   Show this help message.");
}
