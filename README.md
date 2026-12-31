# PackageCorrector

Now rewritten in C# (.NET 11, Native AOT) with zero external dependencies and zero NuGet packages.

## Why?
Because when you decompile a Unity game, things like TextMeshPro (TMPro) also get decompiled, and decompilations aren't perfect at all. Instead of manually fixing the decompiled package's code, shaders, and assets, you can install the real package from Unity Package Manager and use this GUID corrector to swap every decompiled GUID (or compiled DLL script reference) in your project to the real package's GUIDs/fileIDs.

## What is a GUID?
A Globally Unique Identifier (GUID) is a 128-bit hex string that Unity stores in `*.meta` files to track which asset or script is referenced where.

## How it works
Suppose a decompiled `TextMeshPro.cs.meta` has GUID `b375d2c421da9a141a06fc1e9774eae5`, while the real `TextMeshPro.cs.meta` from Package Manager has GUID `446635c639a68754da00264d9ac02476`. PackageCorrector scans both folders to match `*.meta` files (by exact relative path first, then unique bare filename fallback), builds a map of `incorrectGuid -> correctGuid`, and replaces all occurrences across your Unity `Assets` folder in a single parallel pass (skipping binary files and excluded source package folders/files, and preserving encodings/BOMs/line endings).

### Input types and mapping modes
Both the incorrect (decompiled) package and the actual package can be either a **folder** or a managed **`.dll` file**. The Unity project's `Assets` path must always be a folder.

When a `.dll` file is provided, PackageCorrector reads its sibling `<name>.dll.meta` file and requires a valid 32-character hex `guid:` entry. If the `.dll` or its `.meta` file is missing or invalid, the tool exits with code `1`.

| Mode | Incorrect input | Correct input | What is rewritten |
| --- | --- | --- | --- |
| Folder → Folder | Folder with `*.meta` | Folder with `*.meta` | Existing two-pass GUID matching (exact relative path, then unique filename). |
| .dll → .dll | `.dll` + `.dll.meta` | `.dll` + `.dll.meta` | The incorrect DLL GUID is mapped directly to the correct DLL GUID. |
| Folder → .dll | Folder with `.cs` + `.cs.meta` | `.dll` + `.dll.meta` | Each C# script's `{fileID: 11500000, guid: <csGuid>` reference is rewritten to `{fileID: <dllFileId>, guid: <dllGuid>`. |
| .dll → Folder | `.dll` + `.dll.meta` | Folder with `.cs` + `.cs.meta` | Each compiled DLL type reference `{fileID: <dllFileId>, guid: <dllGuid>` is rewritten back to `{fileID: 11500000, guid: <csGuid>`. |

For script-reference rewrites:

- `.cs` files are parsed for `(Namespace, ClassName)` supporting both block-scoped (`namespace Foo.Bar { ... }`) and file-scoped (`namespace Foo.Bar;`) namespaces, ignoring comments and string literals, and preferring the type whose name matches the `.cs` filename (Unity's requirement for `MonoBehaviour`/`ScriptableObject`).
- Types are read directly from the `.dll` metadata using `System.Reflection.Metadata`/`PEReader` (no runtime assembly loading, no external packages). Matching first tries the exact `(Namespace, Name)`, then falls back to a unique type `Name` (ambiguous names are skipped with a warning).
- Unity's MonoScript `fileID` for a type compiled into a DLL is computed as the little-endian signed 32-bit integer from the MD4 digest of the UTF-8 bytes of `"s\0\0\0" + namespace + className`. The MD4 implementation is pure C# and Native AOT compatible.
- Only the `fileID` and `guid` values inside `{fileID: ..., guid: ...}` are changed; surrounding whitespace/formatting and the trailing `, type: 3}` stay intact.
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

### Interactive mode
Run the executable (or via `dotnet run --project PackageCorrector`) and paste the three paths when prompted:

```sh
PackageCorrector
```

- **DecompiledPackagePath**: Decompiled package folder (usually `\Assets\Scripts\[Package]`) **or** a `.dll` file (with its sibling `.dll.meta`).
- **ActualPackagePath**: Real package folder (usually `\Library\PackageCache\[Package]`) **or** a `.dll` file (with its sibling `.dll.meta`).
- **UnityProjectPath**: Path to the Unity project's `Assets` folder (`\Assets`, must be a directory).

### Command-line mode
Pass all three paths directly as arguments (add `--dry-run` to preview changes without modifying any files). The first two paths may be folders or `.dll` files; the third must be the Unity `Assets` folder:

```sh
PackageCorrector "<decompiledPackagePath|dllPath>" "<actualPackagePath|dllPath>" "<unityAssetsPath>" [--dry-run]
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
```

Or run directly from source:

```sh
dotnet run --project PackageCorrector -- "<decompiledPackagePath|dllPath>" "<actualPackagePath|dllPath>" "<unityAssetsPath>" [--dry-run]
```

### Tests
The test project is a zero-dependency console runner (no NuGet test frameworks):

```sh
dotnet run --project PackageCorrector.Tests\PackageCorrector.Tests.csproj -c Release
```

It covers RFC 1320 MD4 vectors, the known `TMPro.TextMeshProUGUI` Unity DLL `fileID` (`1453722849`), C# namespace/comment/string parsing, all mapping modes end-to-end, `--dry-run`, and missing/invalid `.dll.meta` errors.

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
```sh
dotnet build PackageCorrector.sln -c Release
dotnet publish PackageCorrector/PackageCorrector.csproj -c Release -r <rid> -o publish
```

Supported RIDs: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`.
