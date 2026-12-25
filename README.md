# PackageCorrector

Now rewritten in C# (.NET 10) with zero external dependencies.

## Why?
Because when you decompile a Unity game, things like TextMeshPro (TMPro) also get decompiled, and decompilations aren't perfect at all. Instead of manually fixing the decompiled package's code, shaders, and assets, you can install the real package from Unity Package Manager and use this GUID corrector to swap every decompiled GUID in your project to the real package's GUIDs.

## What is a GUID?
A Globally Unique Identifier (GUID) is a 128-bit hex string that Unity stores in `*.meta` files to track which asset or script is referenced where.

## How it works
Suppose a decompiled `TextMeshPro.cs.meta` has GUID `b375d2c421da9a141a06fc1e9774eae5`, while the real `TextMeshPro.cs.meta` from Package Manager has GUID `446635c639a68754da00264d9ac02476`. PackageCorrector scans both folders to match `*.meta` files by filename, builds a map of `incorrectGuid -> correctGuid`, and replaces all occurrences across your Unity `Assets` folder in a single parallel pass (skipping binary files and preserving encodings and line endings).

## Requirements
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (or newer) to build and run from source.

## Usage

### Interactive mode
Run the app and paste the three folder paths when prompted:

```sh
dotnet run --project PackageCorrector
```

- **DecompiledPackagePath**: Folder containing the decompiled package (usually `\Assets\Scripts\[Package]`).
- **ActualPackagePath**: Folder containing the real package (usually `\Library\PackageCache\[Package]`).
- **UnityProjectPath**: Path to the Unity project's `Assets` folder (`\Assets`).

### Command-line mode
Pass all three paths directly as arguments (add `--dry-run` to preview changes without modifying any files):

```sh
dotnet run --project PackageCorrector -- "<decompiledPackagePath>" "<actualPackagePath>" "<unityAssetsPath>" [--dry-run]
```

### Build & Publish
```sh
dotnet build PackageCorrector.sln -c Release
dotnet publish PackageCorrector/PackageCorrector.csproj -c Release -o publish
```
