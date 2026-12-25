# PackageCorrector

Now rewritten in C# (.NET 11, Native AOT) with zero external dependencies.

## Why?
Because when you decompile a Unity game, things like TextMeshPro (TMPro) also get decompiled, and decompilations aren't perfect at all. Instead of manually fixing the decompiled package's code, shaders, and assets, you can install the real package from Unity Package Manager and use this GUID corrector to swap every decompiled GUID in your project to the real package's GUIDs.

## What is a GUID?
A Globally Unique Identifier (GUID) is a 128-bit hex string that Unity stores in `*.meta` files to track which asset or script is referenced where.

## How it works
Suppose a decompiled `TextMeshPro.cs.meta` has GUID `b375d2c421da9a141a06fc1e9774eae5`, while the real `TextMeshPro.cs.meta` from Package Manager has GUID `446635c639a68754da00264d9ac02476`. PackageCorrector scans both folders to match `*.meta` files (by exact relative path first, then unique bare filename fallback), builds a map of `incorrectGuid -> correctGuid`, and replaces all occurrences across your Unity `Assets` folder in a single parallel pass (skipping binary files and excluded package folders, and preserving encodings and line endings).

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
Run the executable (or via `dotnet run --project PackageCorrector`) and paste the three folder paths when prompted:

```sh
PackageCorrector
```

- **DecompiledPackagePath**: Folder containing the decompiled package (usually `\Assets\Scripts\[Package]`).
- **ActualPackagePath**: Folder containing the real package (usually `\Library\PackageCache\[Package]`).
- **UnityProjectPath**: Path to the Unity project's `Assets` folder (`\Assets`).

### Command-line mode
Pass all three paths directly as arguments (add `--dry-run` to preview changes without modifying any files):

```sh
PackageCorrector "<decompiledPackagePath>" "<actualPackagePath>" "<unityAssetsPath>" [--dry-run]
```

Or run directly from source:

```sh
dotnet run --project PackageCorrector -- "<decompiledPackagePath>" "<actualPackagePath>" "<unityAssetsPath>" [--dry-run]
```

### Build & Publish
```sh
dotnet build PackageCorrector.sln -c Release
dotnet publish PackageCorrector/PackageCorrector.csproj -c Release -r <rid> -o publish
```

Supported RIDs: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`.
