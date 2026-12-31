# PackageCorrector

Now rewritten in C# (.NET 11, Native AOT) with zero external dependencies and zero NuGet packages.

## Why?
Because when you decompile a Unity game, things like TextMeshPro (TMPro) also get decompiled, and decompilations aren't perfect at all. Instead of manually fixing the decompiled package's code, shaders, and assets, you can install the real package from Unity Package Manager and use this GUID corrector to swap every decompiled GUID (or compiled DLL script reference) in your project to the real package's GUIDs/fileIDs.

## What is a GUID?
A Globally Unique Identifier (GUID) is a 128-bit hex string that Unity stores in `*.meta` files to track which asset or script is referenced where.

## How it works
Suppose a decompiled `TextMeshPro.cs.meta` has GUID `b375d2c421da9a141a06fc1e9774eae5`, while the real `TextMeshPro.cs.meta` from Package Manager has GUID `446635c639a68754da00264d9ac02476`. PackageCorrector scans both folders to match `*.meta` files (by exact relative path first, then unique bare filename fallback), builds a map of `incorrectGuid -> correctGuid`, and replaces all occurrences across your Unity `Assets` folder in a single parallel pass (skipping binary files and excluded source package folders/files, and preserving encodings/BOMs/line endings). Leftover `.shader` files that did not match by path or filename are additionally matched by their ShaderLab `Shader "Name"` declaration.

### Input types and mapping modes
Both the incorrect (decompiled) package and the actual package can be either a **folder** or a managed **`.dll` file**. The Unity project's `Assets` path must always be a folder.

When a `.dll` file is provided, PackageCorrector reads its sibling `<name>.dll.meta` file and requires a valid 32-character hex `guid:` entry. If the `.dll` or its `.meta` file is missing or invalid, the tool exits with code `1`.

| Mode | Incorrect input | Correct input | What is rewritten |
| --- | --- | --- | --- |
| Folder → Folder | Folder with `*.meta` | Folder with `*.meta` | Existing two-pass GUID matching (exact relative path, then unique filename), plus a third pass matching remaining `.shader` files by exact ShaderLab `Shader "Name"`. |
| .dll → .dll | `.dll` + `.dll.meta` | `.dll` + `.dll.meta` | The incorrect DLL GUID is mapped directly to the correct DLL GUID. |
| Folder → .dll | Folder with `.cs` + `.cs.meta` | `.dll` + `.dll.meta` | Each C# script's `{fileID: 11500000, guid: <csGuid>` reference is rewritten to `{fileID: <dllFileId>, guid: <dllGuid>`. |
| .dll → Folder | `.dll` + `.dll.meta` | Folder with `.cs` + `.cs.meta` | Each compiled DLL type reference `{fileID: <dllFileId>, guid: <dllGuid>` is rewritten back to `{fileID: 11500000, guid: <csGuid>`. |

For script-reference rewrites:

- `.cs` files are parsed for `(Namespace, ClassName)` supporting both block-scoped (`namespace Foo.Bar { ... }`) and file-scoped (`namespace Foo.Bar;`) namespaces, ignoring comments and string literals, and preferring the type whose name matches the `.cs` filename (Unity's requirement for `MonoBehaviour`/`ScriptableObject`).
- Types are read directly from the `.dll` metadata using `System.Reflection.Metadata`/`PEReader` (no runtime assembly loading, no external packages). Matching first tries the exact `(Namespace, Name)`, then falls back to a unique type `Name` (ambiguous names are skipped with a warning).
- Unity's MonoScript `fileID` for a type compiled into a DLL is computed as the little-endian signed 32-bit integer from the MD4 digest of the UTF-8 bytes of `"s\0\0\0" + namespace + className`. The MD4 implementation is pure C# and Native AOT compatible.
- Only the `fileID` and `guid` values inside `{fileID: ..., guid: ...}` are changed; surrounding whitespace/formatting and the trailing `, type: 3}` stay intact.
- In `.dll -> Folder` mode, when several `.cs` files declare the same `(Namespace, ClassName)` (for example `partial` classes split across `TextMeshProUGUI.cs` and `TMPro_UGUI_Private.cs`), the target is chosen deterministically per `(dllFileId, dllGuid)` regardless of filesystem enumeration order: (1) exact filename stem matching the class name, (2) case-insensitive filename stem match, (3) non-matching filename. A filename-matching file silently wins over non-matching partial files; a conflict warning is only emitted when multiple files at the *same* best tier collide (e.g. two `Foo.cs` files in different folders).
- In `Folder -> Folder` mode, after exact relative path and unique bare filename matching, any remaining unmatched `.shader.meta` files whose sibling `.shader` file exists are matched by exact ShaderLab name (`Shader "TextMeshPro/Distance Field"`, parsed case-insensitively with comments/BOM skipped) and mapped `brokenShaderGuid -> actualShaderGuid` (skipped when the GUIDs already match). If several actual `.shader` files declare the same ShaderLab name, PackageCorrector emits a warning and skips that ambiguous match instead of guessing.
- Binary files are skipped, and the source package path/file (including a source `.dll` and its `.dll.meta`) is excluded from rewriting. Use `--dry-run` to preview changes without writing.

## Download
Prebuilt standalone Native AOT binaries (no .NET runtime required) for Windows, Linux, and macOS (`x64` & `arm64`) are available on the [Releases page](https://github.com/ningengit/PackageCorrector/releases).

## Requirements (Building from source)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- Native AOT toolchain for publishing:
  - **Windows**: Visual Studio C++ build tools
  - **Linux**: `clang` and `zlib1g-dev`
  - **macOS**: Xcode Command Line Tools

## Usage

### Invocation modes

| Arguments | Mode |
| --- | --- |
| 0 args (`PackageCorrector`) | Interactive auto mode: detects the Unity project from the current directory or an ancestor, or prompts for one project path. |
| 1 arg (`PackageCorrector <unityProjectPath> [--dry-run] [-v]`) | Auto-detect package pairs for that Unity project (its `Assets` folder is also accepted). |
| 3 args (`PackageCorrector <broken> <actual> <assets> [--dry-run] [-v]`) | Explicit non-interactive mode for scripts/automation, unchanged. |

### Interactive auto mode (0 or 1 args)

```sh
PackageCorrector
PackageCorrector "C:\MyUnityProject"
PackageCorrector "C:\MyUnityProject\Assets"
```

With no arguments, PackageCorrector checks the current working directory and its ancestors for a Unity project (a folder containing `Assets/` plus either `ProjectSettings/` or `Library/`). If one is found it suggests it and asks `Use this Unity project? [Y/n]`. Otherwise it prompts for a single **Unity project path**; you may enter either the project root or its `.../Assets` folder (the parent project folder is resolved automatically).

PackageCorrector then auto-detects broken package sources and ranks **all** matching actual package candidates for each one:

- **Broken sources** under `<project>/Assets`:
  - **Decompiled script folders:** immediate subfolders of `Assets/Scripts/` (if present), folders containing `.asmdef` files, or top-level script-containing folders under `Assets/`. `Assets/Plugins` is still skipped as a folder candidate so individual DLLs inside it are not lumped together.
  - **Compiled `.dll` files:** any `.dll` anywhere under `Assets/` (including `Assets/Plugins/**/*.dll`) that has a valid sibling `<name>.dll.meta` GUID. Their defined `(Namespace, ClassName)` types are read with `DllMetadataReader`.
  - **Dummy-exported shader folders:** any folder under `Assets/` directly containing `.shader` files with the AssetRipper `//DummyShaderTextExporter` marker (for example `Assets/Shader`). Their ShaderLab names are read with `ShaderParser`.
- **Actual package candidates:** folders under `Library/PackageCache/*` and `Packages/*` (their `.cs` types parsed with `CsParser`, their `.shader` names with `ShaderParser`, plus any nested `.dll` types), other `.dll` files with valid `.dll.meta` files under `Assets/`, `Packages/`, or `Library/PackageCache/` (`Library/ScriptAssemblies/` is ignored), and **non-dummy shader folders under `Assets/`** (for example `Assets/TextMesh Pro/Shaders`). Shader folders under `Assets/` are only used as targets for broken dummy-shader folders, so real shaders never pair back to dummy shaders and two real shader folders under `Assets/` never pair with each other.
- **Matching & ranking:** exact `(Namespace, ClassName)` overlap is required for scripts/DLLs, so two types with different namespaces (e.g. `System.Object` vs `UnityEngine.Object`) never match. Shader folders are scored by exact ShaderLab `Shader "Name"` overlap. Candidates are ranked by exact match count (descending), then coverage against the **broken source's** script/type/shader count (`matched / brokenCount`, so `Unity.TextMeshPro.dll` matching inside a larger `com.unity.ugui` package still scores high; for a shared `Assets/Shader` folder mixing shaders from several packages, coverage falls back to the matched shader count), then `.meta` filename overlap as a secondary signal for `Folder -> Folder`. Self-matches and candidates that produce zero remappings are discarded.
- Supported auto-detected modes: `Folder -> Folder`, `Folder -> .dll`, `.dll -> Folder`, and `.dll -> .dll`. Shader pairs use `Folder -> Folder`.

For each broken source with at least one match, the **#1 best match** is shown with the broken path, actual path, mode, match statistics (e.g. `42/45 scripts matched (93.3%, 42 exact namespace+class matches)`, `N/M types matched` for a broken `.dll`, or `2/2 shaders matched (100%, 2 exact ShaderLab name matches)`), and up to 5 sample matched type/script/ShaderLab names (for example `Shader "TextMeshPro/Distance Field", Shader "TextMeshPro/Mobile/Distance Field"`):

```text
  [1/2] Broken: .../Assets/Plugins/Unity.TextMeshPro.dll
       #1 Best match: .../Library/PackageCache/com.unity.textmeshpro@3.0.6
       Mode:   .dll -> Folder
       Match:  3/12 types matched (25%, 3 exact namespace+class matches)
       Samples: TMPro.TextMeshProUGUI, TMPro.TMP_FontAsset
Is this the right match? [Y/n(choose from all matches)/s(kip)/a(ll)/d(ry-run)/m(anual)]:
```

- `y` / Enter accepts the #1 best match for this broken source.
- `n` shows a numbered list of **all** matching candidates (path, mode, match count/percentage, sample types/ShaderLab names). Type a number to pick the right one, or choose `[s]kip` / `[m]anual` (enter a custom actual package folder or `.dll` path for this broken source). If only one match existed, PackageCorrector says no other matches were found and offers `[s]kip` / `[m]anual`. Matching actual shader folders work with the same confirm/list/skip flow.
- `s` skips this broken source and moves on.
- `a` accepts the top match for this and all remaining broken sources (applied together in one session).
- `d` toggles dry-run preview on/off (no files are modified while enabled).
- `m` switches to manual 3-path entry at any time.

If nothing is detected or no source is approved, PackageCorrector falls back smoothly to manual 3-path entry. Before any edits, it shows the resolved `Assets` path and asks `Apply replacements inside '<project>/Assets'? [Y/n]` (with the same `[m]anual` option). All selected broken and actual package paths (including `.dll.meta` files) are excluded from being rewritten inside `Assets/`.

### Manual interactive mode
Choose `[m]anual` at any confirmation prompt (or fall back automatically) to enter all three paths in the classic style:

- **DecompiledPackagePath**: Decompiled package folder (usually `\Assets\Scripts\[Package]`) **or** a `.dll` file (with its sibling `.dll.meta`).
- **ActualPackagePath**: Real package folder (usually `\Library\PackageCache\[Package]`) **or** a `.dll` file (with its sibling `.dll.meta`).
- **UnityProjectPath**: Path to the Unity project's `Assets` folder (`\Assets`, must be a directory).

### Explicit command-line mode (3 args)
Pass all three paths directly as arguments (add `--dry-run` to preview changes without modifying any files). The first two paths may be folders or `.dll` files; the third must be the Unity `Assets` folder:

```sh
PackageCorrector "<decompiledPackagePath|dllPath>" "<actualPackagePath|dllPath>" "<unityAssetsPath>" [--dry-run] [-v|--verbose]
```

Examples:

```sh
# Folder -> Folder (classic)
PackageCorrector ".\Assets\Scripts\MyPackage" ".\Library\PackageCache\com.example.mypackage" ".\Assets"

# Folder (.cs) -> .dll
PackageCorrector ".\Assets\Scripts\MyPackage" ".\Library\PackageCache\com.example.mypackage\Runtime\MyPackage.dll" ".\Assets"

# .dll -> Folder (.cs)
PackageCorrector ".\Assets\Plugins\MyPackage.dll" ".\Library\PackageCache\com.example.mypackage" ".\Assets"

# .dll -> .dll
PackageCorrector ".\Assets\Plugins\MyPackage.dll" ".\Library\PackageCache\com.example.mypackage\Runtime\MyPackage.dll" ".\Assets"

# Preview only
PackageCorrector ".\Assets\Scripts\MyPackage" ".\Library\PackageCache\com.example.mypackage" ".\Assets" --dry-run

# Show detailed per-file planning output
PackageCorrector ".\Assets\Plugins\Unity.TextMeshPro.dll" ".\Library\PackageCache\com.unity.textmeshpro@3.0.6" ".\Assets" --verbose
```

Or run directly from source:

```sh
dotnet run --project PackageCorrector -- "<decompiledPackagePath|dllPath>" "<actualPackagePath|dllPath>" "<unityAssetsPath>" [--dry-run] [-v|--verbose]
```

### Output & verbosity

By default, planning output is concise. Routine per-file noise is suppressed: individual `Mapped: ...` lines, `No matching type in the DLL` skips (e.g. `Editor/` and `Tests/` scripts), `No class/struct/interface/enum declaration found` skips (e.g. `AssemblyInfo.cs`), and `does not match the file name` notes. Instead, a single summary line is printed per prepared pair:

```text
Mapped 51 type(s) (skipped 52 unmatched/non-type script(s); run with --verbose for details)
Mapped 3 file(s) (2 matched by ShaderLab name; run with --verbose for details)
```

Real actionable warnings and errors are always printed: true unresolved mapping conflicts, ambiguous DLL type names, ambiguous ShaderLab names declared by multiple actual `.shader` files, I/O errors, and missing/invalid `.meta` files.

Pass `-v` or `--verbose` (combinable with 0-arg, 1-arg, 3-arg, and `--dry-run` modes) to print all individual `Mapped: ...` lines (including the matched ShaderLab name, e.g. `Mapped: <old> -> <new> (Shader "TextMeshPro/Distance Field": TextMeshPro_Distance Field.shader -> TMP_SDF.shader)`), skipped-file reasons, partial-class resolution notes (which `.cs` file was chosen and why), and filename-mismatch notes:

```sh
PackageCorrector --verbose
PackageCorrector "C:\MyUnityProject" --dry-run -v
PackageCorrector "<broken>" "<actual>" "<assets>" --dry-run --verbose
```

### Tests
The test project is a zero-dependency console runner (no NuGet test frameworks):

```sh
dotnet run --project PackageCorrector.Tests\PackageCorrector.Tests.csproj -c Release
```

It covers RFC 1320 MD4 vectors, the known `TMPro.TextMeshProUGUI` Unity DLL `fileID` (`1453722849`), C# namespace/comment/string parsing, all mapping modes end-to-end, `--dry-run`, missing/invalid `.dll.meta` errors, and `PackageAutoDetector` (folder -> folder, folder -> `.dll`, namespace collision rejection, project-root resolution from `<project>` or `<project>/Assets`, interactive confirmation/rejection/manual/dry-run flows, applying multiple pairs in one session, broken `.dll -> Folder` detection, ranked multi-candidate selection where the user rejects the top match and picks `#2` from the numbered list, deterministic partial-class priority (preferring `InventoryPanel.cs` over an alphabetically earlier `A_InventoryPanel_Private.cs` with 0 conflict warnings, and warning on same-tier ties), concise default vs `-v`/`--verbose` planning output, the ShaderLab header parser (comments/BOM/case-insensitive keyword/dummy marker), Folder -> Folder ShaderLab name mapping with `.mat` `m_Shader` rewrites and ambiguous duplicate-name warnings, and auto-detection pairing dummy `Assets/Shader` folders with real `Assets/TextMesh Pro/Shaders` folders without matching in reverse).

### Recovering ScriptableObject/asset script references in the Unity Editor
After rewriting GUIDs/fileIDs, some already-serialized assets (especially `ScriptableObject` `.asset` files) can keep stale `m_Script` references until Unity reserializes them. Add this static editor class under `Assets/Editor/ResaveAllAssetsTool.cs` and run **Tools → Resave All Assets**:

```csharp
#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

public static class ResaveAllAssetsTool
{
    [MenuItem("Tools/Resave All Assets")]
    public static void ResaveAllAssets()
    {
        AssetDatabase.ForceReserializeAssets();
        AssetDatabase.SaveAssets();
        Debug.Log("Resaved all assets.");
    }
}
#endif
```

### Build & Publish

The main `PackageCorrector` project is configured for Native AOT with:

- `<PublishAot>true</PublishAot>` and `<InvariantGlobalization>true</InvariantGlobalization>` (no `libicu` runtime dependency on Linux, smaller binaries)
- `<StripSymbols>true</StripSymbols>` and `<OptimizationPreference>Speed</OptimizationPreference>`
- Zero external NuGet packages and full trim/AOT compatibility

`PackageCorrector.Tests` stays a normal non-AOT console runner so it can reference and exercise the main project.

```sh
dotnet build PackageCorrector.sln -c Release

dotnet publish PackageCorrector/PackageCorrector.csproj -c Release -r <rid> \
  -p:DebugType=none -p:DebugSymbols=false -p:StripSymbols=true -o publish
```

Supported RIDs: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`.

### CI / Releases

The GitHub Actions workflow (`.github/workflows/release.yml`) builds Native AOT binaries for all six targets on native runners (`windows-latest`, `windows-11-arm`, `ubuntu-latest`, `ubuntu-24.04-arm`, `macos-15-intel`, `macos-15`), installs `clang`/`zlib1g-dev` on Linux, ad-hoc codesigns the macOS binary, strips leftover `.pdb`/`.dbg`/`.dSYM` symbols, smoke-tests `--help` on every runner, and archives the executable as `.zip` (Windows) or `.tar.gz` (Linux/macOS). Action versions are Node 24-native (`actions/checkout@v7`, `actions/setup-dotnet@6`, `actions/upload-artifact@v7`, `actions/download-artifact@v8`).

Releases can be published in two ways:

- **Tag push:** push a tag matching `v*` or `<major>.<minor>.<patch>`.
- **Manual "Run workflow":** enter a `version` tag (e.g. `2.1.0`) and optionally mark it as a `prerelease`. Leave `version` empty to only build all six targets without publishing a release.

The release job resolves `RELEASE_TAG` from the tag or the trimmed `version` input (failing on empty values or whitespace), generates `SHA256SUMS.txt`, and runs `gh release create` targeting the built commit with generated release notes, placing all six archives plus `SHA256SUMS.txt` in the GitHub Release.
