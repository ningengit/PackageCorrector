using System.Diagnostics;

namespace PackageCorrector;

public static class PackageCorrectorApp
{
    private enum ConfirmationAnswer
    {
        Yes,
        No,
        Manual,
        EndOfInput,
    }

    private enum CandidateListOutcome
    {
        Selected,
        Skipped,
        ManualEntry,
        Cancelled,
    }

    public static int Run(string[] args)
    {
        if (args.Any(static a => a is "-h" or "--help"))
        {
            PrintUsage();
            return 0;
        }

        bool dryRun = false;
        bool verbose = false;
        var positionalArgs = new List<string>(3);

        foreach (string arg in args)
        {
            if (arg == "--dry-run")
            {
                dryRun = true;
            }
            else if (arg is "-v" or "--verbose")
            {
                verbose = true;
            }
            else
            {
                positionalArgs.Add(arg);
            }
        }

        return positionalArgs.Count switch
        {
            0 => RunInteractiveAuto(dryRun, verbose),
            1 => RunAutoForProject(NormalizePath(positionalArgs[0]), dryRun, verbose),
            3 => RunExplicitPaths(
                NormalizePath(positionalArgs[0]),
                NormalizePath(positionalArgs[1]),
                NormalizePath(positionalArgs[2]),
                dryRun,
                verbose),
            _ => ShowArgumentError(),
        };
    }

    private static int ShowArgumentError()
    {
        Console.Error.WriteLine("Error: Expected 0 arguments (interactive auto mode), 1 Unity project path, or 3 paths.");
        PrintUsage();
        return 1;
    }

    private static int RunExplicitPaths(
        string incorrectPackagePath,
        string correctPackagePath,
        string unityAssetsPath,
        bool dryRun,
        bool verbose)
    {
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
            plan = BuildPlanWithCallbacks(incorrect, correct, verbose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        PrintPlanSummary(plan, incorrect, correct, verbose);

        if (plan.MappingCount == 0)
        {
            Console.WriteLine("No mappings found.");
            return 0;
        }

        IReadOnlyList<string> excludedPaths = BuildExcludedPaths([(incorrect, correct)]);
        return ExecutePlan(unityAssetsPath, plan, dryRun, excludedPaths);
    }

    private static CorrectionPlan BuildPlanWithCallbacks(
        PackageInput incorrect,
        PackageInput correct,
        bool verbose) =>
        CorrectionPlanner.BuildPlan(
            incorrect,
            correct,
            verbose
                ? mapping => Console.WriteLine($"Mapped: {mapping.IncorrectGuid} -> {mapping.CorrectGuid} ({mapping.RelativePath})")
                : null,
            warning => Console.Error.WriteLine($"Warning: {warning}"),
            verbose ? detail => Console.WriteLine(detail) : null);

    private static void PrintPlanSummary(
        CorrectionPlan plan,
        PackageInput incorrect,
        PackageInput correct,
        bool verbose)
    {
        string verboseHint = verbose ? string.Empty : "; run with --verbose for details";
        if (incorrect.IsDll != correct.IsDll)
        {
            Console.WriteLine(
                $"Mapped {plan.MappingCount} type(s) " +
                $"(skipped {plan.SkippedScriptCount} unmatched/non-type script(s){verboseHint})");
        }
        else if (plan.ShaderNameMatchCount > 0)
        {
            Console.WriteLine(
                $"Mapped {plan.MappingCount} file(s) " +
                $"({plan.ShaderNameMatchCount} matched by ShaderLab name{verboseHint})");
        }
        else
        {
            Console.WriteLine($"Mapped {plan.MappingCount} file(s){verboseHint}");
        }
    }

    private static int RunInteractiveAuto(bool dryRun, bool verbose)
    {
        string? projectRoot = null;

        if (PackageAutoDetector.TryResolveUnityProject(Environment.CurrentDirectory, out string detected))
        {
            Console.WriteLine($"Detected Unity project: {detected}");
            ConfirmationAnswer answer = AskConfirmation("Use this Unity project? [Y/n]");
            if (answer == ConfirmationAnswer.Manual)
            {
                return RunManualInteractive(dryRun, verbose);
            }

            if (answer == ConfirmationAnswer.EndOfInput)
            {
                return 1;
            }

            if (answer == ConfirmationAnswer.Yes)
            {
                projectRoot = detected;
            }
        }

        if (projectRoot is null)
        {
            if (!TryPromptUnityProject(out string promptedProject, out bool manualRequested, out bool aborted))
            {
                if (manualRequested)
                {
                    return RunManualInteractive(dryRun, verbose);
                }

                return aborted ? 1 : 0;
            }

            projectRoot = promptedProject;
        }

        return RunAutoDetection(projectRoot, dryRun, verbose);
    }

    private static int RunAutoForProject(string projectPath, bool dryRun, bool verbose)
    {
        if (!PackageAutoDetector.TryResolveUnityProject(projectPath, out string projectRoot))
        {
            Console.Error.WriteLine(
                $"Error: '{projectPath}' is not a Unity project folder or its Assets folder (expected Assets/ plus ProjectSettings/ or Library/).");
            return 1;
        }

        return RunAutoDetection(projectRoot, dryRun, verbose);
    }

    private static bool TryPromptUnityProject(out string projectRoot, out bool manualRequested, out bool aborted)
    {
        projectRoot = string.Empty;
        manualRequested = false;
        aborted = false;

        while (true)
        {
            Console.WriteLine("Enter the Unity project path (project folder or its Assets folder, or 'm' for manual 3-path entry):");
            string? input = ReadNormalizedLine();
            if (input is null)
            {
                aborted = true;
                return false;
            }

            if (input.Length == 0)
            {
                Console.WriteLine("Path cannot be empty.");
                continue;
            }

            if (IsManualChoice(input))
            {
                manualRequested = true;
                return false;
            }

            if (PackageAutoDetector.TryResolveUnityProject(input, out projectRoot))
            {
                return true;
            }

            Console.WriteLine($"Error: '{input}' is not a Unity project (expected Assets/ plus ProjectSettings/ or Library/).");
        }
    }

    private static int RunAutoDetection(string projectRoot, bool dryRun, bool verbose)
    {
        string assetsPath = System.IO.Path.Combine(projectRoot, "Assets");
        Console.WriteLine();
        Console.WriteLine($"Unity project: {projectRoot}");
        Console.WriteLine($"Assets folder: {assetsPath}");
        Console.WriteLine("Auto-detecting broken -> actual package pairs...");

        List<DetectedPackageSource> sources;
        try
        {
            sources = PackageAutoDetector.DetectSourcesForProject(
                projectRoot,
                warning => Console.Error.WriteLine($"Warning: {warning}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        if (sources.Count == 0)
        {
            Console.WriteLine("No package pairs were auto-detected.");
            Console.WriteLine("Falling back to manual 3-path entry.");
            return RunManualInteractive(dryRun, verbose);
        }

        Console.WriteLine();
        Console.WriteLine($"Detected {sources.Count} package pair(s):");
        return ConfirmAndRunSources(assetsPath, sources, dryRun, verbose);
    }

    private static string FormatMatchStats(DetectedPackagePair pair) =>
        pair.IsShaderPair
            ? $"{pair.MatchCount}/{pair.TotalScripts} shaders matched " +
              $"({pair.MatchPercentage:0.#}%, {pair.ExactNamespaceMatchCount} exact ShaderLab name matches)"
            : $"{pair.MatchCount}/{pair.TotalScripts} {pair.MatchedItemKind} matched " +
              $"({pair.MatchPercentage:0.#}%, {pair.ExactNamespaceMatchCount} exact namespace+class matches)";

    private static void DisplayBestMatch(DetectedPackageSource source, int index, int count)
    {
        DetectedPackagePair best = source.BestMatch;
        Console.WriteLine();
        Console.WriteLine($"  [{index}/{count}] Broken: {source.BrokenPath}");
        Console.WriteLine($"       #1 Best match: {best.ActualPath}");
        Console.WriteLine($"       Mode:   {best.ModeDisplay}");
        Console.WriteLine($"       Match:  {FormatMatchStats(best)}");
        if (best.SampleMatchedTypes.Count > 0)
        {
            Console.WriteLine($"       Samples: {string.Join(", ", best.SampleMatchedTypes)}");
        }

        if (source.Candidates.Count > 1)
        {
            Console.WriteLine(
                $"       Other matches: {source.Candidates.Count - 1} " +
                $"(answer 'n' to see all {source.Candidates.Count} candidates)");
        }
    }

    private static void DisplayCandidateList(DetectedPackageSource source)
    {
        Console.WriteLine();
        Console.WriteLine($"All matching candidates for: {source.BrokenPath}");
        for (int i = 0; i < source.Candidates.Count; i++)
        {
            DetectedPackagePair candidate = source.Candidates[i];
            Console.WriteLine();
            Console.WriteLine($"  [{i + 1}] {candidate.ActualPath}");
            Console.WriteLine($"      Mode:  {candidate.ModeDisplay}");
            Console.WriteLine($"      Match: {FormatMatchStats(candidate)}");
            if (candidate.SampleMatchedTypes.Count > 0)
            {
                Console.WriteLine($"      Samples: {string.Join(", ", candidate.SampleMatchedTypes)}");
            }
        }
    }

    private static int ConfirmAndRunSources(
        string assetsPath,
        List<DetectedPackageSource> sources,
        bool dryRun,
        bool verbose)
    {
        var selected = new List<DetectedPackagePair>();
        bool sessionDryRun = dryRun;

        for (int i = 0; i < sources.Count; i++)
        {
            DetectedPackageSource source = sources[i];
            DisplayBestMatch(source, i + 1, sources.Count);

            while (true)
            {
                string? answer = Prompt(
                    "Is this the right match? [Y/n(choose from all matches)/s(kip)/a(ll)/d(ry-run)/m(anual)]: ");
                if (answer is null)
                {
                    Console.WriteLine("Cancelled.");
                    return 1;
                }

                string choice = answer.ToLowerInvariant();
                if (choice.Length == 0 || choice is "y" or "yes")
                {
                    selected.Add(source.BestMatch);
                    break;
                }

                if (choice is "n" or "no")
                {
                    CandidateListOutcome outcome = ChooseFromCandidateList(source, selected);
                    if (outcome == CandidateListOutcome.Cancelled)
                    {
                        return 1;
                    }

                    if (outcome == CandidateListOutcome.ManualEntry)
                    {
                        return RunManualInteractive(sessionDryRun, verbose);
                    }

                    break;
                }

                if (choice is "s" or "skip")
                {
                    Console.WriteLine($"Skipped: {source.BrokenPath}");
                    break;
                }

                if (choice is "a" or "all")
                {
                    for (int j = i; j < sources.Count; j++)
                    {
                        selected.Add(sources[j].BestMatch);
                    }

                    i = sources.Count;
                    break;
                }

                if (choice is "d" or "dry-run" or "dryrun")
                {
                    sessionDryRun = !sessionDryRun;
                    Console.WriteLine(sessionDryRun
                        ? "Dry-run preview enabled; no files will be modified."
                        : "Dry-run preview disabled; files will be modified when applied.");
                    continue;
                }

                if (IsManualChoice(choice))
                {
                    return RunManualInteractive(sessionDryRun, verbose);
                }

                Console.WriteLine("Please enter y, n, s, a, d, or m.");
            }
        }

        if (selected.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("No package pairs approved. Falling back to manual 3-path entry.");
            return RunManualInteractive(sessionDryRun, verbose);
        }

        Console.WriteLine();
        Console.WriteLine($"Resolved Unity Assets path: '{assetsPath}'");
        string assetPrompt = sessionDryRun
            ? $"Apply replacements inside '{assetsPath}'? (dry-run preview; no files will be modified) [Y/n]"
            : $"Apply replacements inside '{assetsPath}'? [Y/n]";
        ConfirmationAnswer assetAnswer = AskConfirmation(assetPrompt);
        if (assetAnswer == ConfirmationAnswer.Manual)
        {
            return RunManualInteractive(sessionDryRun, verbose);
        }

        if (assetAnswer == ConfirmationAnswer.EndOfInput)
        {
            return 1;
        }

        if (assetAnswer == ConfirmationAnswer.No)
        {
            Console.WriteLine("Cancelled. No files were modified.");
            return 0;
        }

        return ApplyDetectedPairs(assetsPath, selected, sessionDryRun, verbose);
    }

    private static CandidateListOutcome ChooseFromCandidateList(
        DetectedPackageSource source,
        List<DetectedPackagePair> selected)
    {
        if (source.Candidates.Count == 1)
        {
            Console.WriteLine();
            Console.WriteLine("No other matches were found for this broken source.");
            while (true)
            {
                string? answer = Prompt("Choice [s]kip / [m]anual (custom actual package path): ");
                if (answer is null)
                {
                    Console.WriteLine("Cancelled.");
                    return CandidateListOutcome.Cancelled;
                }

                string choice = answer.ToLowerInvariant();
                if (choice is "s" or "skip")
                {
                    Console.WriteLine($"Skipped: {source.BrokenPath}");
                    return CandidateListOutcome.Skipped;
                }

                if (IsManualChoice(choice))
                {
                    return PromptForCustomActualPath(source, selected);
                }

                Console.WriteLine("Please enter s to skip or m to enter a custom actual package path.");
            }
        }

        DisplayCandidateList(source);
        while (true)
        {
            string? answer = Prompt(
                $"Select candidate number (1-{source.Candidates.Count}), [s]kip, or [m]anual (custom actual package path): ");
            if (answer is null)
            {
                Console.WriteLine("Cancelled.");
                return CandidateListOutcome.Cancelled;
            }

            string choice = answer.ToLowerInvariant();
            if (int.TryParse(choice, out int index))
            {
                if (index >= 1 && index <= source.Candidates.Count)
                {
                    DetectedPackagePair chosen = source.Candidates[index - 1];
                    selected.Add(chosen);
                    Console.WriteLine($"Selected: {chosen.ActualPath}");
                    return CandidateListOutcome.Selected;
                }

                Console.WriteLine($"Please enter a number between 1 and {source.Candidates.Count}.");
                continue;
            }

            if (choice is "s" or "skip")
            {
                Console.WriteLine($"Skipped: {source.BrokenPath}");
                return CandidateListOutcome.Skipped;
            }

            if (IsManualChoice(choice))
            {
                return PromptForCustomActualPath(source, selected);
            }

            Console.WriteLine(
                $"Please enter a number between 1 and {source.Candidates.Count}, s to skip, or m for a custom actual package path.");
        }
    }

    private static CandidateListOutcome PromptForCustomActualPath(
        DetectedPackageSource source,
        List<DetectedPackagePair> selected)
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine($"Enter a custom actual package folder or .dll path for: {source.BrokenPath}");
            string? input = ReadNormalizedLine();
            if (input is null)
            {
                Console.WriteLine("Cancelled.");
                return CandidateListOutcome.Cancelled;
            }

            if (input.Length == 0)
            {
                Console.WriteLine("Path cannot be empty (enter 's' to skip).");
                continue;
            }

            if (input.Equals("s", StringComparison.OrdinalIgnoreCase) ||
                input.Equals("skip", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"Skipped: {source.BrokenPath}");
                return CandidateListOutcome.Skipped;
            }

            if (!PackageInput.TryResolve(input, out PackageInput? actualInput, out string? actualError) ||
                actualInput is null)
            {
                Console.Error.WriteLine($"Error: Actual package path: {actualError}");
                continue;
            }

            if (!PackageInput.TryResolve(source.BrokenPath, out PackageInput? brokenInput, out string? brokenError) ||
                brokenInput is null)
            {
                Console.Error.WriteLine($"Error: Broken package path: {brokenError}");
                return CandidateListOutcome.Skipped;
            }

            PackageMappingMode mode = (brokenInput.IsDll, actualInput.IsDll) switch
            {
                (false, false) => PackageMappingMode.FolderToFolder,
                (false, true) => PackageMappingMode.FolderToDll,
                (true, false) => PackageMappingMode.DllToFolder,
                (true, true) => PackageMappingMode.DllToDll,
            };
            var customPair = new DetectedPackagePair(
                source.BrokenPath,
                actualInput.Path,
                mode,
                0,
                0,
                0,
                0,
                0,
                []);
            selected.Add(customPair);
            Console.WriteLine($"Selected custom actual package: {actualInput.Path} ({customPair.ModeDisplay})");
            return CandidateListOutcome.Selected;
        }
    }

    private static int ApplyDetectedPairs(
        string assetsPath,
        List<DetectedPackagePair> selected,
        bool dryRun,
        bool verbose)
    {
        Console.WriteLine();
        Console.WriteLine("Building mapping rules...");

        var plans = new List<CorrectionPlan>();
        var pairs = new List<(PackageInput Incorrect, PackageInput Correct)>();

        foreach (DetectedPackagePair pair in selected)
        {
            Console.WriteLine($"Preparing: {pair.BrokenPath} -> {pair.ActualPath} ({pair.ModeDisplay})");
            if (!TryResolvePackage("Broken package path", pair.BrokenPath, out PackageInput? incorrect) ||
                !TryResolvePackage("Actual package path", pair.ActualPath, out PackageInput? correct))
            {
                return 1;
            }

            CorrectionPlan plan;
            try
            {
                plan = BuildPlanWithCallbacks(incorrect, correct, verbose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }

            PrintPlanSummary(plan, incorrect, correct, verbose);

            if (plan.MappingCount == 0)
            {
                Console.WriteLine("No mappings found for this pair; skipping.");
                continue;
            }

            plans.Add(plan);
            pairs.Add((incorrect, correct));
        }

        if (plans.Count == 0)
        {
            Console.WriteLine("No mappings found.");
            return 0;
        }

        CorrectionPlan combined = MergePlans(plans);
        if (combined.MappingCount == 0)
        {
            Console.WriteLine("No mappings found.");
            return 0;
        }

        IReadOnlyList<string> excludedPaths = BuildExcludedPaths(pairs);
        return ExecutePlan(assetsPath, combined, dryRun, excludedPaths);
    }

    private static CorrectionPlan MergePlans(List<CorrectionPlan> plans)
    {
        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scriptRules = new List<ScriptReferenceRule>();
        var scriptKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CorrectionPlan plan in plans)
        {
            foreach ((string oldGuid, string newGuid) in plan.GuidMap)
            {
                if (!guidMap.TryGetValue(oldGuid, out string? existing))
                {
                    guidMap[oldGuid] = newGuid;
                }
                else if (!string.Equals(existing, newGuid, StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine(
                        $"Warning: conflicting GUID mapping for {oldGuid}: {existing} vs {newGuid}; keeping first.");
                }
            }

            foreach (ScriptReferenceRule rule in plan.ScriptRules)
            {
                string key = rule.OldFileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + rule.OldGuid;
                if (scriptKeys.Add(key))
                {
                    scriptRules.Add(rule);
                }
            }
        }

        return new CorrectionPlan(guidMap, scriptRules);
    }

    private static IReadOnlyList<string> BuildExcludedPaths(IEnumerable<(PackageInput Incorrect, PackageInput Correct)> pairs)
    {
        var excluded = new List<string>();
        foreach ((PackageInput incorrect, PackageInput correct) in pairs)
        {
            excluded.Add(incorrect.Path);
            if (incorrect.IsDll)
            {
                excluded.Add(incorrect.Path + ".meta");
            }

            excluded.Add(correct.Path);
            if (correct.IsDll)
            {
                excluded.Add(correct.Path + ".meta");
            }
        }

        return excluded;
    }

    private static int ExecutePlan(
        string unityAssetsPath,
        CorrectionPlan plan,
        bool dryRun,
        IReadOnlyList<string> excludedPaths)
    {
        Console.WriteLine();
        Console.WriteLine(dryRun
            ? "Scanning Unity project files (dry run)..."
            : "Processing Unity project files...");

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

    private static int RunManualInteractive(bool dryRun, bool verbose)
    {
        Console.WriteLine();
        Console.WriteLine("Manual path entry:");
        string incorrectPackagePath = NormalizePath(PromptForPath(
            "Give the path to the Incorrect GUIDs (the decompiled package folder, or a .dll file), usually '/Assets/Scripts/[Package]':"));
        string correctPackagePath = NormalizePath(PromptForPath(
            "Give the path to the actual package (the package folder, or a .dll file), usually '/Library/PackageCache/[Package]':"));
        string unityAssetsPath = NormalizePath(PromptForPath(
            "Give the path to the Unity project's 'Assets' folder '/Assets':"));

        return RunExplicitPaths(incorrectPackagePath, correctPackagePath, unityAssetsPath, dryRun, verbose);
    }

    private static ConfirmationAnswer AskConfirmation(string prompt)
    {
        while (true)
        {
            string? answer = Prompt(prompt + " (or [m]anual): ");
            if (answer is null)
            {
                return ConfirmationAnswer.EndOfInput;
            }

            string choice = answer.Trim().ToLowerInvariant();
            if (choice.Length == 0 || choice is "y" or "yes")
            {
                return ConfirmationAnswer.Yes;
            }

            if (choice is "n" or "no")
            {
                return ConfirmationAnswer.No;
            }

            if (IsManualChoice(choice))
            {
                return ConfirmationAnswer.Manual;
            }

            Console.WriteLine("Please answer y or n (or m for manual entry).");
        }
    }

    private static string? Prompt(string prompt)
    {
        Console.Write(prompt);
        string? line = Console.ReadLine();
        if (line is null)
        {
            Console.WriteLine();
            return null;
        }

        return line.Trim();
    }

    private static string? ReadNormalizedLine() => NormalizePathOrNull(Console.ReadLine());

    private static string? NormalizePathOrNull(string? path) =>
        path is null ? null : NormalizePath(path);

    private static bool IsManualChoice(string value) =>
        value.Trim().Equals("m", StringComparison.OrdinalIgnoreCase) ||
        value.Trim().Equals("manual", StringComparison.OrdinalIgnoreCase);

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
        Console.WriteLine("  PackageCorrector [-v|--verbose]");
        Console.WriteLine("  PackageCorrector <unityProjectPath> [--dry-run] [-v|--verbose]");
        Console.WriteLine("  PackageCorrector <decompiledPackagePath|dllPath> <actualPackagePath|dllPath> <unityAssetsPath> [--dry-run] [-v|--verbose]");
        Console.WriteLine();
        Console.WriteLine("Invocation modes:");
        Console.WriteLine("  0 args   Interactive auto mode. Detects a Unity project from the current directory or an ancestor,");
        Console.WriteLine("           or prompts for one project path (its Assets folder is also accepted).");
        Console.WriteLine("  1 arg    Auto-detect package pairs for the given Unity project folder (or its Assets folder).");
        Console.WriteLine("  3 args   Explicit non-interactive mode for scripts/automation (paths may be folders or .dll files).");
        Console.WriteLine();
        Console.WriteLine("Auto mode discovers broken package folders (Assets/Scripts/*, .asmdef folders, top-level");
        Console.WriteLine("script folders), broken .dll files anywhere under Assets (including Assets/Plugins), and");
        Console.WriteLine("dummy-exported .shader folders (marked with //DummyShaderTextExporter). Broken folders/dlls");
        Console.WriteLine("are matched against package folders in Library/PackageCache/* and Packages/* (their .cs");
        Console.WriteLine("scripts, shaders, and nested .dlls), other managed .dll files, and non-dummy shader folders");
        Console.WriteLine("under Assets (only as targets for broken shaders), ranked by exact Namespace.Class or");
        Console.WriteLine("ShaderLab name overlap and coverage of the broken source.");
        Console.WriteLine("For each broken source the #1 best match is shown; answer y to accept, n to pick from a");
        Console.WriteLine("numbered list of all matches (or enter a custom actual path), s to skip, a to accept all");
        Console.WriteLine("remaining top matches, d to toggle dry-run preview, or m for manual 3-path entry.");
        Console.WriteLine("The target Assets folder must still be confirmed before any files are modified.");
        Console.WriteLine();
        Console.WriteLine("Paths:");
        Console.WriteLine("  unityProjectPath       Unity project folder, or its Assets folder.");
        Console.WriteLine("  decompiledPackagePath  Decompiled package folder or a managed .dll file.");
        Console.WriteLine("  actualPackagePath      Actual package folder or a managed .dll file.");
        Console.WriteLine("                         A .dll file requires a sibling <name>.dll.meta with a 32-char hex GUID.");
        Console.WriteLine("  unityAssetsPath        The Unity project's 'Assets' folder (must be a directory).");
        Console.WriteLine();
        Console.WriteLine("Modes:");
        Console.WriteLine("  Folder -> Folder       Match *.meta files by relative path, then unique filename, then");
        Console.WriteLine("                         remaining .shader files by exact ShaderLab Shader \"Name\".");
        Console.WriteLine("  .dll -> .dll           Map the decompiled DLL GUID directly to the actual DLL GUID.");
        Console.WriteLine("  Folder -> .dll         Rewrite CS script references (fileID 11500000) to Unity DLL script fileIDs.");
        Console.WriteLine("  .dll -> Folder         Rewrite Unity DLL script references back to CS script references.");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --dry-run        Report which files would be modified without writing changes.");
        Console.WriteLine("  -v, --verbose    Show per-file planning details (mapped entries, skipped scripts, partial-class");
        Console.WriteLine("                   resolution notes, and filename-mismatch notes). By default only concise");
        Console.WriteLine("                   summaries and real warnings/errors are printed.");
        Console.WriteLine("  -h, --help       Show this help message.");
    }
}
