using System.Globalization;
using System.Text;
using PackageCorrector;

namespace PackageCorrector.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main()
    {
        Run("MD4 RFC 1320 test vectors", TestMd4Rfc1320Vectors);
        Run("Unity DLL fileID known vector", TestUnityFileIdKnownVector);
        Run("C# parser namespaces/comments/strings", TestCsParser);
        Run("ShaderLab header parser", TestShaderParser);
        Run("Folder -> Folder two-pass mapping unchanged", TestFolderToFolderEndToEnd);
        Run("Folder -> Folder ShaderLab name match and material rewrite", TestFolderToFolderShaderNameMatch);
        Run("Folder -> Folder ambiguous ShaderLab name warns and skips", TestFolderToFolderAmbiguousShaderName);
        Run("Folder -> .dll end-to-end", TestFolderToDllEndToEnd);
        Run(".dll -> Folder end-to-end", TestDllToFolderEndToEnd);
        Run(".dll -> .dll end-to-end", TestDllToDllEndToEnd);
        Run("--dry-run does not modify files", TestDryRun);
        Run("Missing/invalid .dll.meta fails with exit code 1", TestMissingOrInvalidMeta);
        Run("DLL type matching fallback and ambiguity", TestDllTypeMatchingFallbackAndAmbiguity);
        Run(".dll -> Folder prefers filename-matching partial class", TestDllToFolderPartialClassPriority);
        Run("Default output is concise; --verbose shows planning details", TestVerboseVsConciseOutput);
        Run("Auto-detect Folder -> Folder package pair", TestAutoDetectorFolderToFolder);
        Run("Auto-detect Folder -> .dll package pair", TestAutoDetectorFolderToDll);
        Run("Auto-detect rejects namespace collision", TestAutoDetectorRejectsNamespaceCollision);
        Run("Interactive auto mode confirms, rejects, and supports manual/dry-run", TestInteractiveAutoMode);
        Run("Interactive 0-arg detects project from current directory", TestInteractiveZeroArgCurrentDirectory);
        Run("Interactive approves multiple pairs in one session", TestInteractiveMultiplePairs);
        Run("Auto-detect broken .dll -> package folder", TestAutoDetectorBrokenDllToPackageFolder);
        Run("Auto-detect ranks all matches and interactive picks #2", TestAutoDetectorRanksAndPicksSecondMatch);
        Run("Auto-detect dummy shader folder -> real shader folder", TestAutoDetectorShaderFolders);

        Console.WriteLine();
        Console.WriteLine($"Passed: {_passed}, Failed: {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"PASS: {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL: {name}");
            Console.WriteLine($"      {ex.Message.Replace("\n", "\n      ")}");
        }
    }

    private static void TestMd4Rfc1320Vectors()
    {
        (string Input, string ExpectedHex)[] vectors =
        [
            ("", "31d6cfe0d16ae931b73c59d7e0c089c0"),
            ("a", "bde52cb31de33e46245e05fbdbd6fb24"),
            ("abc", "a448017aaf21d8525fc10ae87aa6729d"),
            ("message digest", "d9130a8164549fe818874806e1c7014b"),
            ("abcdefghijklmnopqrstuvwxyz", "d79e1c308aa5bbcdeea8ed63df412da9"),
            ("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", "043f8582f241db351ce627e153e7f0e4"),
            ("12345678901234567890123456789012345678901234567890123456789012345678901234567890", "e33b4ddc9c38f2199c3e7b164fcc0536"),
        ];

        foreach ((string input, string expectedHex) in vectors)
        {
            byte[] hash = Md4.HashData(Encoding.ASCII.GetBytes(input));
            AssertEqual(expectedHex, Convert.ToHexString(hash).ToLowerInvariant(), $"MD4('{input}')");
        }

        // Cross-check the two-block padding path (length exactly in the 56..63 byte range).
        byte[] fiftySix = Md4.HashData(Encoding.ASCII.GetBytes(new string('a', 56)));
        AssertEqual(16, fiftySix.Length, "MD4 digest length");
    }

    private static void TestUnityFileIdKnownVector()
    {
        // Real Unity prefabs reference TextMeshProUGUI from a .dll as fileID 1453722849.
        AssertEqual(1453722849, UnityFileId.ComputeDllFileId("TMPro", "TextMeshProUGUI"), "TMPro.TextMeshProUGUI fileID");
        AssertEqual(
            UnityFileId.ComputeDllFileId(string.Empty, "GlobalThing"),
            UnityFileId.ComputeDllFileId(null, "GlobalThing"),
            "null and empty namespace should hash identically");
    }

    private static void TestCsParser()
    {
        const string source = """
            // namespace Fake { class InventoryPanel { } }
            /* namespace Fake2 { class Wrong { } } */
            namespace Game.UI;
            public sealed class Helper { }
            [System.Serializable]
            public class InventoryPanel : Base
            {
                private const string Text = "namespace InsideString { class Nope { } }";
                private const char Brace = '}';
            }
            """;

        CsTypeDeclaration? resolved = CsParser.ResolveScriptType("InventoryPanel.cs", source, out bool matchesFileName);
        AssertTrue(matchesFileName, "filename match preferred");
        AssertTrue(resolved is not null, "type resolved");
        AssertEqual("Game.UI", resolved!.Namespace, "file-scoped namespace");
        AssertEqual("InventoryPanel", resolved.Name, "preferred class name");

        const string blockSource = """
            namespace A.B
            {
                public partial class Foo<T> where T : class
                {
                    private class Nested { }
                }

                namespace C
                {
                    class Inner { }
                }
            }
            """;

        List<CsTypeDeclaration> blockTypes = CsParser.ParseTypes(blockSource);
        AssertTrue(blockTypes.Any(t => t is { Namespace: "A.B", Name: "Foo" }), "block-scoped namespace type");
        AssertTrue(blockTypes.Any(t => t is { Namespace: "A.B.C", Name: "Inner" }), "nested block namespace type");
        AssertTrue(blockTypes.All(t => t.Name != "Nested"), "nested type ignored");

        List<CsTypeDeclaration> globalTypes = CsParser.ParseTypes("public class GlobalThing { }");
        AssertEqual(1, globalTypes.Count, "global namespace type count");
        AssertEqual(string.Empty, globalTypes[0].Namespace, "global namespace");
        AssertEqual("GlobalThing", globalTypes[0].Name, "global type name");
    }

    private static void TestShaderParser()
    {
        ShaderInfo standard = ShaderParser.Parse("""
            Shader "TextMeshPro/Distance Field"
            {
                Properties { _MainTex ("Font Texture", 2D) = "white" {} }
                SubShader { Pass { } }
            }
            """);
        AssertEqual("TextMeshPro/Distance Field", standard.ShaderName, "standard ShaderLab name");
        AssertTrue(!standard.IsDummyExport, "normal shader is not a dummy export");

        string commented = "\uFEFF// leading line comment\n/* block\n   comment */\n  sHaDeR /* inline */ \"Custom/Test Shader\"\n{\n}\n";
        ShaderInfo parsed = ShaderParser.Parse(commented);
        AssertEqual("Custom/Test Shader", parsed.ShaderName, "case-insensitive keyword with BOM and comments");
        AssertTrue(!parsed.IsDummyExport, "commented shader is not a dummy export");

        ShaderInfo dummy = ShaderParser.Parse("//DummyShaderTextExporter\nShader \"Dummy/Thing\"\n{\n}\n");
        AssertTrue(dummy.IsDummyExport, "dummy export marker detected");
        AssertEqual("Dummy/Thing", dummy.ShaderName, "dummy shader name parsed");

        ShaderInfo body = ShaderParser.Parse("""
            Shader "Header/Name"
            {
                // Shader "Wrong/BodyName"
                SubShader { Pass { } }
            }
            """);
        AssertEqual("Header/Name", body.ShaderName, "parser stops at the top-level declaration");

        AssertTrue(ShaderParser.Parse("// no declaration here").ShaderName is null, "missing declaration returns null");
        AssertTrue(ShaderParser.Parse("ShaderX \"Not/A/Keyword\"").ShaderName is null, "keyword must be a full identifier");
    }

    private static void TestFolderToFolderEndToEnd()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string incorrectFolder = Path.Combine(root, "DecompiledPackage");
            string correctFolder = Path.Combine(root, "ActualPackage");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(Path.Combine(incorrectFolder, "Runtime"));
            Directory.CreateDirectory(Path.Combine(incorrectFolder, "Moved"));
            Directory.CreateDirectory(Path.Combine(correctFolder, "Runtime"));

            const string exactOldGuid = "10101010101010101010101010101010";
            const string exactNewGuid = "20202020202020202020202020202020";
            const string fallbackOldGuid = "30303030303030303030303030303030";
            const string fallbackNewGuid = "40404040404040404040404040404040";

            // Exact relative path match.
            WriteMeta(Path.Combine(incorrectFolder, "Runtime", "Bar.cs.meta"), exactOldGuid);
            WriteMeta(Path.Combine(correctFolder, "Runtime", "Bar.cs.meta"), exactNewGuid);

            // Unique bare filename fallback despite different folders.
            WriteMeta(Path.Combine(incorrectFolder, "Moved", "Foo.cs.meta"), fallbackOldGuid);
            WriteMeta(Path.Combine(correctFolder, "Runtime", "Foo.cs.meta"), fallbackNewGuid);

            string assetPath = Path.Combine(assets, "Data.asset");
            string original =
                "first: {fileID: 11500000, guid: " + exactOldGuid + ", type: 3}\n" +
                "second: {fileID: 11500000, guid: " + fallbackOldGuid + ", type: 3}\n";
            File.WriteAllText(assetPath, original);

            (int exitCode, _, string stderr) = RunApp(incorrectFolder, correctFolder, assets);
            AssertEqual(0, exitCode, $"exit code (stderr: {stderr})");

            string expected =
                "first: {fileID: 11500000, guid: " + exactNewGuid + ", type: 3}\n" +
                "second: {fileID: 11500000, guid: " + fallbackNewGuid + ", type: 3}\n";
            AssertEqual(expected, File.ReadAllText(assetPath), "folder -> folder GUID replacement");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestFolderToFolderShaderNameMatch()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string broken = Path.Combine(assets, "Shader");
            string actual = Path.Combine(assets, "TextMesh Pro", "Shaders");
            Directory.CreateDirectory(broken);
            Directory.CreateDirectory(actual);
            Directory.CreateDirectory(Path.Combine(assets, "Materials"));

            const string oldGuid = "11111111111111111111111111111111";
            const string newGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string oldUnrelatedGuid = "22222222222222222222222222222222";

            WriteShader(
                broken,
                "TextMeshPro_Distance Field",
                oldGuid,
                "//DummyShaderTextExporter\nShader \"TextMeshPro/Distance Field\"\n{\n}\n");
            WriteShader(
                actual,
                "TMP_SDF",
                newGuid,
                "Shader \"TextMeshPro/Distance Field\"\n{\n}\n");
            WriteShader(
                broken,
                "Unrelated",
                oldUnrelatedGuid,
                "//DummyShaderTextExporter\nShader \"Other/Unrelated\"\n{\n}\n");
            WriteShader(
                actual,
                "TMP_Other",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                "Shader \"Other/Different\"\n{\n}\n");

            string material = Path.Combine(assets, "Materials", "Test.mat");
            File.WriteAllText(
                material,
                "m_Shader: {fileID: 4800000, guid: " + oldGuid + ", type: 3}\n" +
                "m_Unrelated: {fileID: 4800000, guid: " + oldUnrelatedGuid + ", type: 3}\n");

            (int exitCode, string stdout, string stderr) = RunApp(broken, actual, assets);
            AssertEqual(0, exitCode, $"shader name match exit code (stderr: {stderr})");
            AssertTrue(
                stdout.Contains(
                    "Mapped 1 file(s) (1 matched by ShaderLab name; run with --verbose for details)",
                    StringComparison.Ordinal),
                $"concise summary includes ShaderLab matched count: {stdout}");

            string expected =
                "m_Shader: {fileID: 4800000, guid: " + newGuid + ", type: 3}\n" +
                "m_Unrelated: {fileID: 4800000, guid: " + oldUnrelatedGuid + ", type: 3}\n";
            AssertEqual(expected, File.ReadAllText(material), "shader GUID remapped while unrelated shader stays intact");

            (exitCode, stdout, stderr) = RunApp("--verbose", "--dry-run", broken, actual, assets);
            AssertEqual(0, exitCode, $"verbose shader run exit code (stderr: {stderr})");
            AssertTrue(
                stdout.Contains(
                    $"Mapped: {oldGuid} -> {newGuid} (Shader \"TextMeshPro/Distance Field\": TextMeshPro_Distance Field.shader -> TMP_SDF.shader)",
                    StringComparison.Ordinal),
                $"verbose shader mapping line: {stdout}");
            AssertTrue(
                stdout.Contains("Mapped 1 file(s) (1 matched by ShaderLab name)", StringComparison.Ordinal),
                $"verbose summary includes ShaderLab matched count: {stdout}");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestFolderToFolderAmbiguousShaderName()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string broken = Path.Combine(root, "BrokenShaders");
            string actual = Path.Combine(root, "ActualShaders");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(broken);
            Directory.CreateDirectory(actual);

            const string oldGuid = "33333333333333333333333333333333";
            WriteShader(
                broken,
                "Broken",
                oldGuid,
                "//DummyShaderTextExporter\nShader \"Duplicate/Name\"\n{\n}\n");
            WriteShader(
                actual,
                "DupA",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "Shader \"Duplicate/Name\"\n{\n}\n");
            WriteShader(
                actual,
                "DupB",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                "Shader \"Duplicate/Name\"\n{\n}\n");

            string material = Path.Combine(assets, "Test.mat");
            string original = "m_Shader: {fileID: 4800000, guid: " + oldGuid + ", type: 3}\n";
            File.WriteAllText(material, original);

            (int exitCode, string stdout, string stderr) = RunApp("--dry-run", broken, actual, assets);
            AssertEqual(0, exitCode, $"ambiguous shader exit code (stderr: {stderr})");
            AssertTrue(
                stderr.Contains("Skipped ambiguous ShaderLab name", StringComparison.Ordinal) &&
                stderr.Contains("Duplicate/Name", StringComparison.Ordinal),
                $"ambiguous ShaderLab warning: {stderr}");
            AssertTrue(stdout.Contains("No mappings found.", StringComparison.Ordinal), "ambiguous shader is skipped cleanly");
            AssertEqual(original, File.ReadAllText(material), "ambiguous shader mapping must not modify files");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestFolderToDllEndToEnd()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string incorrectFolder = Path.Combine(root, "DecompiledPackage");
            string scriptsFolder = Path.Combine(incorrectFolder, "Scripts");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(scriptsFolder);

            const string csGuid = "11111111111111111111111111111111";
            const string inventoryGuid = "22222222222222222222222222222222";
            const string globalGuid = "33333333333333333333333333333333";
            const string settingsGuid = "44444444444444444444444444444444";
            const string dllGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

            WriteScript(scriptsFolder, "TextMeshProUGUI", csGuid, """
                using UnityEngine;
                // namespace Fake { class TextMeshProUGUI { } }
                namespace TMPro
                {
                    public class TextMeshProUGUI : MonoBehaviour
                    {
                        private const string Text = "namespace InsideString { class Nope { } }";
                    }
                }
                """);

            WriteScript(scriptsFolder, "InventoryPanel", inventoryGuid, """
                namespace Game.UI;
                public sealed class InventoryPanel : MonoBehaviour
                {
                }
                """);

            WriteScript(scriptsFolder, "GlobalThing", globalGuid, """
                public class GlobalThing
                {
                }
                """);

            WriteScript(scriptsFolder, "SettingsAsset", settingsGuid, """
                namespace Game.UI
                {
                    [System.Serializable]
                    public class SettingsAsset : ScriptableObject { }
                }
                """);

            string dllPath = Path.Combine(root, "ActualPackage", "Fixture.dll");
            CopyFixtureDll(dllPath, dllGuid);

            string excludedSource = Path.Combine(incorrectFolder, "DoNotRewrite.txt");
            File.WriteAllText(excludedSource, $"m_Script: {{fileID: 11500000, guid: {csGuid}, type: 3}}\n");

            string prefabPath = Path.Combine(assets, "Prefab.prefab");
            string prefabText =
                "m_Script: {fileID: 11500000, guid: " + csGuid + ", type: 3}\r\n" +
                "m_Inventory: {fileID: 11500000,guid: " + inventoryGuid + ", type: 3}\r\n" +
                "m_Global: {  fileID:   11500000 ,  guid:   " + globalGuid + " , type: 3}\r\n" +
                "m_Unrelated: {fileID: 11500000, guid: 99999999999999999999999999999999, type: 3}\r\n";
            File.WriteAllText(prefabPath, prefabText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            string settingsPath = Path.Combine(assets, "Settings.asset");
            string settingsText = "m_Script: {fileID: 11500000, guid: " + settingsGuid + ", type: 3}\n";
            File.WriteAllText(settingsPath, settingsText);

            string binaryPath = Path.Combine(assets, "Binary", "blob.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(binaryPath)!);
            byte[] binaryOriginal =
            [
                0x00, 0x01, 0x02, 0x03,
                .. Encoding.ASCII.GetBytes($"{{fileID: 11500000, guid: {csGuid}, type: 3}}\n"),
            ];
            File.WriteAllBytes(binaryPath, binaryOriginal);

            (int exitCode, _, string stderr) = RunApp(incorrectFolder, dllPath, assets);
            AssertEqual(0, exitCode, $"exit code (stderr: {stderr})");

            string tmpFileId = UnityFileId.ComputeDllFileId("TMPro", "TextMeshProUGUI").ToString(CultureInfo.InvariantCulture);
            string inventoryFileId = UnityFileId.ComputeDllFileId("Game.UI", "InventoryPanel").ToString(CultureInfo.InvariantCulture);
            string globalFileId = UnityFileId.ComputeDllFileId(string.Empty, "GlobalThing").ToString(CultureInfo.InvariantCulture);

            string expectedPrefab =
                "m_Script: {fileID: " + tmpFileId + ", guid: " + dllGuid + ", type: 3}\r\n" +
                "m_Inventory: {fileID: " + inventoryFileId + ",guid: " + dllGuid + ", type: 3}\r\n" +
                "m_Global: {  fileID:   " + globalFileId + " ,  guid:   " + dllGuid + " , type: 3}\r\n" +
                "m_Unrelated: {fileID: 11500000, guid: 99999999999999999999999999999999, type: 3}\r\n";
            AssertFileHasUtf8BomAndText(prefabPath, expectedPrefab);

            string settingsFileId = UnityFileId.ComputeDllFileId("Game.UI", "SettingsAsset").ToString(CultureInfo.InvariantCulture);
            string expectedSettings = "m_Script: {fileID: " + settingsFileId + ", guid: " + dllGuid + ", type: 3}\n";
            AssertEqual(expectedSettings, File.ReadAllText(settingsPath), "ScriptableObject asset m_Script");
            AssertBytesEqual(binaryOriginal, File.ReadAllBytes(binaryPath), "binary file must be skipped");
            AssertEqual(
                $"m_Script: {{fileID: 11500000, guid: {csGuid}, type: 3}}\n",
                File.ReadAllText(excludedSource),
                "excluded source package file must not be rewritten");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestDllToFolderEndToEnd()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string brokenDll = Path.Combine(root, "BrokenPackage", "Fixture.dll");
            string correctFolder = Path.Combine(root, "CorrectPackage");
            string scriptsFolder = Path.Combine(correctFolder, "Scripts");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(scriptsFolder);

            const string brokenDllGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string inventoryGuid = "55555555555555555555555555555555";
            const string globalGuid = "66666666666666666666666666666666";
            const string legacyGuid = "77777777777777777777777777777777";

            CopyFixtureDll(brokenDll, brokenDllGuid);

            WriteScript(scriptsFolder, "InventoryPanel", inventoryGuid, """
                namespace Game.UI;
                public sealed class InventoryPanel { }
                """);

            WriteScript(scriptsFolder, "GlobalThing", globalGuid, """
                public class GlobalThing { }
                """);

            WriteScript(scriptsFolder, "BrokenDllOnly", legacyGuid, """
                namespace Game.Legacy
                {
                    public sealed class BrokenDllOnly { }
                }
                """);

            string excludedSource = Path.Combine(correctFolder, "DoNotRewrite.txt");
            string inventoryFileId = UnityFileId.ComputeDllFileId("Game.UI", "InventoryPanel").ToString(CultureInfo.InvariantCulture);
            File.WriteAllText(excludedSource, $"m_Script: {{fileID: {inventoryFileId}, guid: {brokenDllGuid}, type: 3}}\n");

            string prefabPath = Path.Combine(assets, "Prefab.prefab");
            string globalFileId = UnityFileId.ComputeDllFileId(string.Empty, "GlobalThing").ToString(CultureInfo.InvariantCulture);
            string legacyFileId = UnityFileId.ComputeDllFileId("Game.Legacy", "BrokenDllOnly").ToString(CultureInfo.InvariantCulture);
            string prefabText =
                "m_Script: {fileID: " + inventoryFileId + ", guid: " + brokenDllGuid + ", type: 3}\n" +
                "m_Global: {fileID: " + globalFileId + ", guid: " + brokenDllGuid + ", type: 3}\n" +
                "m_Legacy: { fileID: " + legacyFileId + " , guid: " + brokenDllGuid + " , type: 3}\n" +
                "m_UnknownFileId: {fileID: 12345, guid: " + brokenDllGuid + ", type: 3}\n";
            File.WriteAllText(prefabPath, prefabText);

            (int exitCode, _, string stderr) = RunApp(brokenDll, correctFolder, assets);
            AssertEqual(0, exitCode, $"exit code (stderr: {stderr})");

            string expectedPrefab =
                "m_Script: {fileID: 11500000, guid: " + inventoryGuid + ", type: 3}\n" +
                "m_Global: {fileID: 11500000, guid: " + globalGuid + ", type: 3}\n" +
                "m_Legacy: { fileID: 11500000 , guid: " + legacyGuid + " , type: 3}\n" +
                "m_UnknownFileId: {fileID: 12345, guid: " + brokenDllGuid + ", type: 3}\n";
            AssertEqual(expectedPrefab, File.ReadAllText(prefabPath), ".dll -> Folder rewrites");
            AssertEqual(
                $"m_Script: {{fileID: {inventoryFileId}, guid: {brokenDllGuid}, type: 3}}\n",
                File.ReadAllText(excludedSource),
                "excluded correct package file must not be rewritten");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestDllToDllEndToEnd()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string plugins = Path.Combine(assets, "Plugins");
            Directory.CreateDirectory(plugins);

            const string brokenDllGuid = "cccccccccccccccccccccccccccccccc";
            const string correctDllGuid = "dddddddddddddddddddddddddddddddd";

            string brokenDll = Path.Combine(plugins, "Broken.dll");
            string correctDll = Path.Combine(root, "ActualPackage", "Fixture.dll");
            CopyFixtureDll(brokenDll, brokenDllGuid);
            CopyFixtureDll(correctDll, correctDllGuid);

            string prefabPath = Path.Combine(assets, "Prefab.prefab");
            string prefabText =
                "m_Script: {fileID: 1453722849, guid: " + brokenDllGuid + ", type: 3}\n" +
                "m_Plain: " + brokenDllGuid + "\n";
            File.WriteAllText(prefabPath, prefabText);

            byte[] brokenDllBefore = File.ReadAllBytes(brokenDll);
            string brokenMetaPath = brokenDll + ".meta";
            string brokenMetaBefore = File.ReadAllText(brokenMetaPath);

            (int exitCode, _, string stderr) = RunApp(brokenDll, correctDll, assets);
            AssertEqual(0, exitCode, $"exit code (stderr: {stderr})");

            string expectedPrefab =
                "m_Script: {fileID: 1453722849, guid: " + correctDllGuid + ", type: 3}\n" +
                "m_Plain: " + correctDllGuid + "\n";
            AssertEqual(expectedPrefab, File.ReadAllText(prefabPath), ".dll -> .dll plain GUID mapping");
            AssertBytesEqual(brokenDllBefore, File.ReadAllBytes(brokenDll), "source .dll must not be modified");
            AssertEqual(brokenMetaBefore, File.ReadAllText(brokenMetaPath), "source .dll.meta must be excluded");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestDryRun()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string scriptsFolder = Path.Combine(root, "Package", "Scripts");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(scriptsFolder);

            const string csGuid = "12121212121212121212121212121212";
            const string dllGuid = "abababababababababababababababab";
            WriteScript(scriptsFolder, "GlobalThing", csGuid, "public class GlobalThing { }\n");
            string dllPath = Path.Combine(root, "ActualPackage", "Fixture.dll");
            CopyFixtureDll(dllPath, dllGuid);

            string prefabPath = Path.Combine(assets, "Prefab.prefab");
            string original = $"m_Script: {{fileID: 11500000, guid: {csGuid}, type: 3}}\n";
            File.WriteAllText(prefabPath, original);

            (int exitCode, string stdout, string stderr) = RunApp("--dry-run", Path.Combine(root, "Package"), dllPath, assets);
            AssertEqual(0, exitCode, $"exit code (stderr: {stderr})");
            AssertEqual(original, File.ReadAllText(prefabPath), "--dry-run must not write changes");
            AssertTrue(stdout.Contains("[Dry Run] Would correct:", StringComparison.Ordinal), "dry run output");
            AssertTrue(stdout.Contains("Files matched: 1", StringComparison.Ordinal), "dry run matched count");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestMissingOrInvalidMeta()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string correctFolder = Path.Combine(root, "CorrectPackage");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(correctFolder);

            string dllWithoutMeta = Path.Combine(root, "MissingMeta", "Fixture.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(dllWithoutMeta)!);
            File.Copy(FixtureDllPath, dllWithoutMeta, overwrite: true);

            (int exitCode, _, string stderr) = RunApp(dllWithoutMeta, correctFolder, assets);
            AssertEqual(1, exitCode, "missing .dll.meta exit code");
            AssertTrue(stderr.Contains(".dll.meta", StringComparison.OrdinalIgnoreCase), $"missing meta error message: {stderr}");

            string invalidMetaDll = Path.Combine(root, "InvalidMeta", "Fixture.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(invalidMetaDll)!);
            File.Copy(FixtureDllPath, invalidMetaDll, overwrite: true);
            File.WriteAllText(invalidMetaDll + ".meta", "fileFormatVersion: 2\nguid: not-a-valid-guid\n");

            (exitCode, _, stderr) = RunApp(correctFolder, invalidMetaDll, assets);
            AssertEqual(1, exitCode, "invalid .dll.meta exit code");
            AssertTrue(stderr.Contains(".dll.meta", StringComparison.OrdinalIgnoreCase), $"invalid meta error message: {stderr}");

            string missingDll = Path.Combine(root, "MissingDll", "DoesNotExist.dll");
            (exitCode, _, stderr) = RunApp(missingDll, correctFolder, assets);
            AssertEqual(1, exitCode, "missing .dll exit code");
            AssertTrue(stderr.Contains("DLL", StringComparison.OrdinalIgnoreCase), $"missing dll error message: {stderr}");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestDllTypeMatchingFallbackAndAmbiguity()
    {
        string root = CreateTempDir();
        try
        {
            string scriptsFolder = Path.Combine(root, "Scripts");
            Directory.CreateDirectory(scriptsFolder);

            const string fallbackGuid = "34343434343434343434343434343434";
            const string ambiguousGuid = "56565656565656565656565656565656";
            WriteScript(scriptsFolder, "FallbackUnique", fallbackGuid, """
                namespace Wrong.Namespace;
                public sealed class FallbackUnique { }
                """);
            WriteScript(scriptsFolder, "AmbiguousName", ambiguousGuid, """
                namespace Game.UI
                {
                    public sealed class AmbiguousName { }
                }
                """);

            string dllPath = Path.Combine(root, "ActualPackage", "Fixture.dll");
            CopyFixtureDll(dllPath, "abababababababababababababababab");

            AssertTrue(PackageInput.TryResolve(scriptsFolder, out PackageInput? incorrect, out string? error), error ?? "resolve folder");
            AssertTrue(PackageInput.TryResolve(dllPath, out PackageInput? correct, out error), error ?? "resolve dll");

            var warnings = new List<string>();
            CorrectionPlan plan = CorrectionPlanner.BuildPlan(
                incorrect!,
                correct!,
                onWarning: warnings.Add);

            AssertEqual(1, plan.ScriptRules.Count, "only the unique-name fallback should be mapped");
            ScriptReferenceRule rule = plan.ScriptRules[0];
            AssertEqual(11500000, rule.OldFileId, "fallback old fileID");
            AssertEqual(fallbackGuid, rule.OldGuid, "fallback old guid");
            AssertEqual(
                UnityFileId.ComputeDllFileId("Game.Real", "FallbackUnique"),
                rule.NewFileId,
                "fallback uses the matched DLL namespace");
            AssertTrue(warnings.Any(w => w.Contains("Ambiguous", StringComparison.Ordinal)), "ambiguous warning emitted");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestDllToFolderPartialClassPriority()
    {
        string root = CreateTempDir();
        try
        {
            const string brokenDllGuid = "abababababababababababababababab";
            string brokenDll = Path.Combine(root, "Broken", "Fixture.dll");
            CopyFixtureDll(brokenDll, brokenDllGuid);
            AssertTrue(PackageInput.TryResolve(brokenDll, out PackageInput? brokenInput, out string? brokenError), brokenError ?? "resolve dll");

            const string privateGuid = "11111111111111111111111111111111";
            const string primaryGuid = "22222222222222222222222222222222";

            string correctFolder = Path.Combine(root, "Correct");
            Directory.CreateDirectory(correctFolder);
            // Alphabetically earlier non-matching partial file must lose to MyComponent.cs-style primary file.
            WriteScript(correctFolder, "A_InventoryPanel_Private", privateGuid, """
                namespace Game.UI;
                public partial class InventoryPanel { }
                """);
            WriteScript(correctFolder, "InventoryPanel", primaryGuid, """
                namespace Game.UI;
                public partial class InventoryPanel { }
                """);

            AssertTrue(PackageInput.TryResolve(correctFolder, out PackageInput? correctInput, out string? folderError), folderError ?? "resolve folder");

            var warnings = new List<string>();
            var details = new List<string>();
            CorrectionPlan plan = CorrectionPlanner.BuildPlan(
                brokenInput!,
                correctInput!,
                onWarning: warnings.Add,
                onDetail: details.Add);

            AssertEqual(1, plan.ScriptRules.Count, "one rule for the shared partial type");
            ScriptReferenceRule rule = plan.ScriptRules[0];
            AssertEqual(primaryGuid, rule.NewGuid, "filename-matching primary file selected");
            AssertEqual(brokenDllGuid, rule.OldGuid, "rule maps from the broken DLL GUID");
            AssertEqual(UnityFileId.ComputeDllFileId("Game.UI", "InventoryPanel"), rule.OldFileId, "broken DLL fileID");
            AssertEqual(11500000, rule.NewFileId, "target CS script fileID");
            AssertEqual(0, warnings.Count, "no conflict warning for non-matching partial file");
            AssertTrue(
                details.Any(d => d.Contains("Partial class resolution", StringComparison.Ordinal) &&
                                 d.Contains("InventoryPanel.cs", StringComparison.Ordinal) &&
                                 d.Contains("A_InventoryPanel_Private.cs", StringComparison.Ordinal)),
                "verbose partial-class resolution note emitted");

            // Two files at the same best tier (both exact filename matches in different folders) must warn.
            const string tieGuidA = "33333333333333333333333333333333";
            const string tieGuidB = "44444444444444444444444444444444";
            string conflictFolder = Path.Combine(root, "Conflict");
            Directory.CreateDirectory(Path.Combine(conflictFolder, "A"));
            Directory.CreateDirectory(Path.Combine(conflictFolder, "B"));
            WriteScript(Path.Combine(conflictFolder, "A"), "InventoryPanel", tieGuidA, """
                namespace Game.UI;
                public partial class InventoryPanel { }
                """);
            WriteScript(Path.Combine(conflictFolder, "B"), "InventoryPanel", tieGuidB, """
                namespace Game.UI;
                public partial class InventoryPanel { }
                """);
            AssertTrue(PackageInput.TryResolve(conflictFolder, out PackageInput? conflictInput, out string? conflictError), conflictError ?? "resolve conflict folder");

            var conflictWarnings = new List<string>();
            CorrectionPlan conflictPlan = CorrectionPlanner.BuildPlan(
                brokenInput!,
                conflictInput!,
                onWarning: conflictWarnings.Add);

            AssertEqual(1, conflictPlan.ScriptRules.Count, "one rule for same-tier tie");
            AssertEqual(tieGuidA, conflictPlan.ScriptRules[0].NewGuid, "same-tier tie resolved deterministically by relative path");
            AssertTrue(
                conflictWarnings.Any(w => w.Contains("Conflicting script mapping", StringComparison.Ordinal)),
                "same-tier tie emits a conflict warning");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestVerboseVsConciseOutput()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string scriptsFolder = Path.Combine(root, "Package", "Scripts");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(scriptsFolder);
            Directory.CreateDirectory(Path.Combine(scriptsFolder, "Editor"));
            Directory.CreateDirectory(Path.Combine(scriptsFolder, "Tests"));

            string brokenDll = Path.Combine(root, "Broken", "Fixture.dll");
            CopyFixtureDll(brokenDll, "abababababababababababababababab");

            WriteScript(scriptsFolder, "InventoryPanel", "11111111111111111111111111111111", """
                namespace Game.UI;
                public sealed class InventoryPanel { }
                """);
            WriteScript(scriptsFolder, "Mismatch", "22222222222222222222222222222222", """
                namespace Game.UI
                {
                    public class SettingsAsset { }
                }
                """);
            WriteScript(Path.Combine(scriptsFolder, "Editor"), "OnlyEditor", "33333333333333333333333333333333", """
                namespace Game.Editor;
                public sealed class OnlyEditor { }
                """);
            WriteScript(Path.Combine(scriptsFolder, "Tests"), "OnlyTests", "44444444444444444444444444444444", """
                namespace Game.Tests;
                public sealed class OnlyTests { }
                """);
            WriteScript(scriptsFolder, "AssemblyInfo", "55555555555555555555555555555555", """
                // No type declaration in this file.
                """);

            (int exitCode, string stdout, string stderr) = RunApp(brokenDll, scriptsFolder, assets);
            AssertEqual(0, exitCode, $"concise exit code (stderr: {stderr})");
            string conciseCombined = stdout + "\n" + stderr;
            AssertTrue(
                stdout.Contains(
                    "Mapped 2 type(s) (skipped 3 unmatched/non-type script(s); run with --verbose for details)",
                    StringComparison.Ordinal),
                $"concise summary line: {stdout}");
            AssertTrue(!stdout.Contains("Mapped: ", StringComparison.Ordinal), "default omits per-file Mapped lines");
            AssertTrue(!conciseCombined.Contains("No matching type in the DLL", StringComparison.Ordinal), "default omits unmatched DLL type skips");
            AssertTrue(!conciseCombined.Contains("No class/struct/interface/enum declaration found", StringComparison.Ordinal), "default omits non-type skips");
            AssertTrue(!conciseCombined.Contains("does not match the file name", StringComparison.Ordinal), "default omits filename-mismatch notes");
            AssertTrue(!conciseCombined.Contains("Editor/OnlyEditor.cs", StringComparison.Ordinal), "default omits Editor skip spam");
            AssertTrue(!conciseCombined.Contains("Tests/OnlyTests.cs", StringComparison.Ordinal), "default omits Tests skip spam");

            (exitCode, stdout, stderr) = RunApp("--verbose", "--dry-run", brokenDll, scriptsFolder, assets);
            AssertEqual(0, exitCode, $"verbose exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("Mapped: ", StringComparison.Ordinal), "verbose prints Mapped lines");
            AssertTrue(
                stdout.Contains("No matching type in the DLL for 'Game.Editor.OnlyEditor' ('Editor/OnlyEditor.cs')", StringComparison.Ordinal),
                "verbose prints Editor skip reason");
            AssertTrue(
                stdout.Contains("No matching type in the DLL for 'Game.Tests.OnlyTests' ('Tests/OnlyTests.cs')", StringComparison.Ordinal),
                "verbose prints Tests skip reason");
            AssertTrue(
                stdout.Contains("No class/struct/interface/enum declaration found in 'AssemblyInfo.cs'", StringComparison.Ordinal),
                "verbose prints non-type skip reason");
            AssertTrue(
                stdout.Contains("Type 'SettingsAsset' in 'Mismatch.cs' does not match the file name", StringComparison.Ordinal),
                "verbose prints filename-mismatch note");
            AssertTrue(
                stdout.Contains("Mapped 2 type(s) (skipped 3 unmatched/non-type script(s))", StringComparison.Ordinal),
                "verbose prints summary without verbose hint");

            (exitCode, stdout, stderr) = RunApp("-v", brokenDll, scriptsFolder, assets);
            AssertEqual(0, exitCode, $"-v exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("Mapped: ", StringComparison.Ordinal), "-v alias enables verbose output");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestAutoDetectorFolderToFolder()
    {
        (string root, string broken, string actual, string assets, string _) = CreateDetectedFolderProject();
        try
        {
            AssertTrue(PackageAutoDetector.TryResolveUnityProject(root, out string resolvedFromRoot), "resolve from project root");
            AssertEqual(Path.GetFullPath(root), resolvedFromRoot, "project root resolution");
            AssertTrue(PackageAutoDetector.TryResolveUnityProject(assets, out string resolvedFromAssets), "resolve from Assets folder");
            AssertEqual(Path.GetFullPath(root), resolvedFromAssets, "Assets folder resolves to parent project root");

            List<DetectedPackagePair> pairs = PackageAutoDetector.DetectPairs(root);
            AssertEqual(1, pairs.Count, "one detected pair");
            DetectedPackagePair pair = pairs[0];
            AssertEqual(Path.GetFullPath(broken), pair.BrokenPath, "broken path");
            AssertEqual(Path.GetFullPath(actual), pair.ActualPath, "actual path");
            AssertEqual(PackageMappingMode.FolderToFolder, pair.Mode, "mode");
            AssertEqual("Folder -> Folder", pair.ModeDisplay, "mode display");
            AssertEqual(2, pair.MatchCount, "match count");
            AssertEqual(2, pair.TotalScripts, "total scripts");
            AssertEqual(100.0, pair.MatchPercentage, "match percentage");
            AssertEqual(2, pair.ExactNamespaceMatchCount, "exact namespace matches");
            AssertEqual(2, pair.MetaFilenameOverlap, "meta filename overlap");
            AssertTrue(pair.SampleMatchedTypes.Contains("Game.UI.InventoryPanel"), "sample InventoryPanel");
            AssertTrue(pair.SampleMatchedTypes.Contains("Game.UI.SettingsAsset"), "sample SettingsAsset");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestAutoDetectorFolderToDll()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string broken = Path.Combine(assets, "Scripts", "TmpPkg");
            Directory.CreateDirectory(Path.Combine(broken, "Runtime"));
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));

            WriteScript(Path.Combine(broken, "Runtime"), "TextMeshProUGUI", "12121212121212121212121212121212", """
                namespace TMPro
                {
                    public class TextMeshProUGUI { }
                }
                """);
            WriteScript(Path.Combine(broken, "Runtime"), "InventoryPanel", "34343434343434343434343434343434", """
                namespace Game.UI;
                public sealed class InventoryPanel { }
                """);

            string dllPath = Path.Combine(assets, "Plugins", "TmpPkg.dll");
            CopyFixtureDll(dllPath, "abababababababababababababababab");

            List<DetectedPackagePair> pairs = PackageAutoDetector.DetectPairs(root);
            AssertEqual(1, pairs.Count, "one detected folder -> dll pair");
            DetectedPackagePair pair = pairs[0];
            AssertEqual(Path.GetFullPath(broken), pair.BrokenPath, "broken path");
            AssertEqual(Path.GetFullPath(dllPath), pair.ActualPath, "actual dll path");
            AssertEqual(PackageMappingMode.FolderToDll, pair.Mode, "mode");
            AssertEqual("Folder -> .dll", pair.ModeDisplay, "mode display");
            AssertEqual(2, pair.MatchCount, "match count");
            AssertEqual(2, pair.TotalScripts, "total scripts");
            AssertEqual(2, pair.ExactNamespaceMatchCount, "exact namespace matches");
            AssertEqual(0, pair.MetaFilenameOverlap, "dll has no meta overlap");
            AssertTrue(pair.SampleMatchedTypes.Contains("TMPro.TextMeshProUGUI"), "sample TextMeshProUGUI");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestAutoDetectorRejectsNamespaceCollision()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string broken = Path.Combine(assets, "Scripts", "Collision");
            string actual = Path.Combine(root, "Library", "PackageCache", "com.unity.ugui@1.0.0");
            Directory.CreateDirectory(broken);
            Directory.CreateDirectory(actual);
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));

            WriteScript(broken, "Object", "55555555555555555555555555555555", """
                namespace System
                {
                    public class Object { }
                }
                """);
            WriteScript(actual, "Object", "66666666666666666666666666666666", """
                namespace UnityEngine
                {
                    public class Object { }
                }
                """);

            // Also expose a real DLL containing UnityEngine.Object; System.Object still must not pair.
            // Placed under Packages/ so it is only an actual candidate (not a broken DLL under Assets).
            CopyFixtureDll(Path.Combine(root, "Packages", "UnityEngine.dll"), "edededededededededededededededed");

            List<DetectedPackagePair> pairs = PackageAutoDetector.DetectPairs(root);
            AssertEqual(0, pairs.Count, "namespace collision must not produce a pair");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestInteractiveAutoMode()
    {
        const string expectedPrefab =
            "m_Script: {fileID: 11500000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\n" +
            "m_Settings: {fileID: 11500000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 3}\n";

        (string root, string broken, string actual, string assets, string prefab) = CreateDetectedFolderProject();
        try
        {
            (int exitCode, string stdout, string stderr) = RunAppWithInput("y\ny\n", root);
            AssertEqual(0, exitCode, $"confirm exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("2/2 scripts matched", StringComparison.Ordinal), "stats displayed");
            AssertTrue(stdout.Contains("Apply replacements inside", StringComparison.Ordinal), "Assets confirmation displayed");
            AssertEqual(expectedPrefab, File.ReadAllText(prefab), "confirmed interactive rewrite");
        }
        finally
        {
            DeleteTempDir(root);
        }

        (root, broken, actual, assets, prefab) = CreateDetectedFolderProject();
        try
        {
            string original = File.ReadAllText(prefab);
            (int exitCode, string stdout, _) = RunAppWithInput("n\ns\n", assets);
            AssertEqual(1, exitCode, "skipping the only match falls back to manual entry and EOF fails validation");
            AssertTrue(stdout.Contains("No other matches were found", StringComparison.Ordinal), "single-match message");
            AssertTrue(stdout.Contains("Falling back to manual", StringComparison.Ordinal), "manual fallback message");
            AssertEqual(original, File.ReadAllText(prefab), "skipped pair must not modify files");
        }
        finally
        {
            DeleteTempDir(root);
        }

        (root, broken, actual, assets, prefab) = CreateDetectedFolderProject();
        try
        {
            (int exitCode, string stdout, string stderr) = RunAppWithInput(
                $"m\n{broken}\n{actual}\n{assets}\n",
                root);
            AssertEqual(0, exitCode, $"manual fallback exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("Manual path entry", StringComparison.Ordinal), "manual entry prompt");
            AssertEqual(expectedPrefab, File.ReadAllText(prefab), "manual fallback rewrite");
        }
        finally
        {
            DeleteTempDir(root);
        }

        (root, broken, actual, assets, prefab) = CreateDetectedFolderProject();
        try
        {
            string original = File.ReadAllText(prefab);
            (int exitCode, string stdout, string stderr) = RunAppWithInput("d\ny\ny\n", root);
            AssertEqual(0, exitCode, $"dry-run choice exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("[Dry Run] Would correct:", StringComparison.Ordinal), "dry-run output");
            AssertEqual(original, File.ReadAllText(prefab), "dry-run choice must not modify files");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestInteractiveZeroArgCurrentDirectory()
    {
        (string root, _, _, _, string prefab) = CreateDetectedFolderProject();
        string originalDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(Path.Combine(root, "Assets", "Scripts", "MyPkg", "Runtime"));
            (int exitCode, string stdout, string stderr) = RunAppWithInput("y\ny\ny\n");
            AssertEqual(0, exitCode, $"0-arg auto exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("Detected Unity project:", StringComparison.Ordinal), "cwd project detection");
            AssertTrue(stdout.Contains("Use this Unity project? [Y/n]", StringComparison.Ordinal), "project confirmation");

            const string expectedPrefab =
                "m_Script: {fileID: 11500000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\n" +
                "m_Settings: {fileID: 11500000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 3}\n";
            AssertEqual(expectedPrefab, File.ReadAllText(prefab), "0-arg auto rewrite");
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            DeleteTempDir(root);
        }
    }

    private static void TestInteractiveMultiplePairs()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string brokenA = Path.Combine(assets, "Scripts", "PkgA");
            string brokenB = Path.Combine(assets, "Scripts", "PkgB");
            string actualA = Path.Combine(root, "Library", "PackageCache", "com.example.pkga@1.0.0");
            Directory.CreateDirectory(Path.Combine(brokenA, "Runtime"));
            Directory.CreateDirectory(Path.Combine(brokenB, "Runtime"));
            Directory.CreateDirectory(Path.Combine(actualA, "Runtime"));
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));

            const string oldGuidA = "13131313131313131313131313131313";
            const string newGuidA = "acacacacacacacacacacacacacacacac";
            const string oldGuidB = "24242424242424242424242424242424";
            const string newGuidB = "bdbdbdbdbdbdbdbdbdbdbdbdbdbdbdbd";

            // Use a namespace absent from FixtureTypes so PkgB.dll (a broken DLL under Assets as well as
            // the actual target for PkgB) does not also match this package.
            WriteScript(Path.Combine(brokenA, "Runtime"), "InventoryPanel", oldGuidA, """
                namespace Game.Inventory;
                public sealed class InventoryPanel { }
                """);
            WriteScript(Path.Combine(actualA, "Runtime"), "InventoryPanel", newGuidA, """
                namespace Game.Inventory;
                public sealed class InventoryPanel { }
                """);

            WriteScript(Path.Combine(brokenB, "Runtime"), "TextMeshProUGUI", oldGuidB, """
                namespace TMPro
                {
                    public class TextMeshProUGUI { }
                }
                """);
            string dllB = Path.Combine(assets, "Plugins", "PkgB.dll");
            CopyFixtureDll(dllB, newGuidB);

            string excludedSource = Path.Combine(brokenB, "DoNotRewrite.txt");
            string excludedSourceText = $"m_Script: {{fileID: 11500000, guid: {oldGuidB}, type: 3}}\n";
            File.WriteAllText(excludedSource, excludedSourceText);
            string dllMetaBefore = File.ReadAllText(dllB + ".meta");

            string prefab = Path.Combine(assets, "Prefab.prefab");
            File.WriteAllText(
                prefab,
                "m_A: {fileID: 11500000, guid: " + oldGuidA + ", type: 3}\n" +
                "m_B: {fileID: 11500000, guid: " + oldGuidB + ", type: 3}\n");

            (int exitCode, string stdout, string stderr) = RunAppWithInput("a\ny\n", root);
            AssertEqual(0, exitCode, $"multi-pair exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("Detected 2 package pair(s)", StringComparison.Ordinal), "two pairs detected");

            string tmpFileId = UnityFileId.ComputeDllFileId("TMPro", "TextMeshProUGUI").ToString(CultureInfo.InvariantCulture);
            string expectedPrefab =
                "m_A: {fileID: 11500000, guid: " + newGuidA + ", type: 3}\n" +
                "m_B: {fileID: " + tmpFileId + ", guid: " + newGuidB + ", type: 3}\n";
            AssertEqual(expectedPrefab, File.ReadAllText(prefab), "both approved pairs applied in one session");
            AssertEqual(excludedSourceText, File.ReadAllText(excludedSource), "broken source excluded from rewrite");
            AssertEqual(dllMetaBefore, File.ReadAllText(dllB + ".meta"), "actual DLL meta excluded from rewrite");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestAutoDetectorBrokenDllToPackageFolder()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string package = Path.Combine(root, "Library", "PackageCache", "com.unity.textmeshpro@3.0.6");
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(package, "Runtime"));

            string brokenDll = Path.Combine(assets, "Plugins", "Unity.TextMeshPro.dll");
            CopyFixtureDll(brokenDll, "abababababababababababababababab");

            WriteScript(Path.Combine(package, "Runtime"), "TextMeshProUGUI", "cdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd", """
                namespace TMPro
                {
                    public class TextMeshProUGUI { }
                }
                """);
            WriteScript(Path.Combine(package, "Runtime"), "TMP_FontAsset", "efefefefefefefefefefefefefefefef", """
                namespace TMPro
                {
                    public class TMP_FontAsset { }
                }
                """);

            List<DetectedPackageSource> sources = PackageAutoDetector.DetectSources(root);
            AssertEqual(1, sources.Count, "one broken source");
            DetectedPackageSource source = sources[0];
            AssertEqual(Path.GetFullPath(brokenDll), source.BrokenPath, "broken dll path");
            AssertEqual(1, source.Candidates.Count, "one match for broken dll");
            DetectedPackagePair pair = source.BestMatch;
            AssertEqual(Path.GetFullPath(package), pair.ActualPath, "actual package folder");
            AssertEqual(PackageMappingMode.DllToFolder, pair.Mode, "mode");
            AssertEqual(".dll -> Folder", pair.ModeDisplay, "mode display");
            AssertEqual(1, pair.MatchCount, "match count");
            AssertEqual(10, pair.TotalScripts, "broken dll type count");
            AssertEqual(1, pair.ExactNamespaceMatchCount, "exact namespace match count");
            AssertEqual(0, pair.MetaFilenameOverlap, "no meta overlap for dll source");
            AssertTrue(pair.SampleMatchedTypes.Contains("TMPro.TextMeshProUGUI"), "sample matched type");
            AssertEqual(100.0 / 10.0, pair.MatchPercentage, "coverage against broken dll type count");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestAutoDetectorRanksAndPicksSecondMatch()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string broken = Path.Combine(assets, "Scripts", "MyPkg");
            string topPackage = Path.Combine(root, "Library", "PackageCache", "com.example.best@1.0.0");
            string secondPackage = Path.Combine(root, "Library", "PackageCache", "com.example.alt@1.0.0");
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(broken, "Runtime"));
            Directory.CreateDirectory(Path.Combine(topPackage, "Runtime"));
            Directory.CreateDirectory(Path.Combine(secondPackage, "Runtime"));

            const string oldPanelGuid = "11111111111111111111111111111111";
            const string oldSettingsGuid = "22222222222222222222222222222222";
            const string topPanelGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string topSettingsGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string secondPanelGuid = "cccccccccccccccccccccccccccccccc";

            WriteScript(Path.Combine(broken, "Runtime"), "InventoryPanel", oldPanelGuid, """
                namespace Game.UI;
                public sealed class InventoryPanel { }
                """);
            WriteScript(Path.Combine(broken, "Runtime"), "SettingsAsset", oldSettingsGuid, """
                namespace Game.UI
                {
                    public class SettingsAsset { }
                }
                """);

            WriteScript(Path.Combine(topPackage, "Runtime"), "InventoryPanel", topPanelGuid, """
                namespace Game.UI;
                public sealed class InventoryPanel { }
                """);
            WriteScript(Path.Combine(topPackage, "Runtime"), "SettingsAsset", topSettingsGuid, """
                namespace Game.UI
                {
                    public class SettingsAsset { }
                }
                """);
            WriteScript(Path.Combine(secondPackage, "Runtime"), "InventoryPanel", secondPanelGuid, """
                namespace Game.UI;
                public sealed class InventoryPanel { }
                """);

            string prefab = Path.Combine(assets, "Prefabs", "Test.prefab");
            Directory.CreateDirectory(Path.GetDirectoryName(prefab)!);
            File.WriteAllText(
                prefab,
                "m_Panel: {fileID: 11500000, guid: " + oldPanelGuid + ", type: 3}\n" +
                "m_Settings: {fileID: 11500000, guid: " + oldSettingsGuid + ", type: 3}\n");

            List<DetectedPackageSource> sources = PackageAutoDetector.DetectSources(root);
            AssertEqual(1, sources.Count, "one broken source");
            AssertEqual(2, sources[0].Candidates.Count, "two ranked candidates");
            DetectedPackagePair first = sources[0].Candidates[0];
            DetectedPackagePair second = sources[0].Candidates[1];
            AssertEqual(Path.GetFullPath(topPackage), first.ActualPath, "#1 is the package with more matches");
            AssertEqual(Path.GetFullPath(secondPackage), second.ActualPath, "#2 is the package with fewer matches");
            AssertEqual(2, first.MatchCount, "top match count");
            AssertEqual(100.0, first.MatchPercentage, "top coverage");
            AssertEqual(1, second.MatchCount, "second match count");
            AssertEqual(50.0, second.MatchPercentage, "second coverage");
            AssertTrue(second.SampleMatchedTypes.Contains("Game.UI.InventoryPanel"), "second sample");
            AssertTrue(!second.SampleMatchedTypes.Contains("Game.UI.SettingsAsset"), "second lacks SettingsAsset sample");

            (int exitCode, string stdout, string stderr) = RunAppWithInput("n\n2\ny\n", root);
            AssertEqual(0, exitCode, $"pick #2 exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("All matching candidates", StringComparison.Ordinal), "candidate list displayed");
            AssertTrue(
                stdout.Contains("Selected: " + Path.GetFullPath(secondPackage), StringComparison.Ordinal),
                "selected second candidate");
            string expectedPrefab =
                "m_Panel: {fileID: 11500000, guid: " + secondPanelGuid + ", type: 3}\n" +
                "m_Settings: {fileID: 11500000, guid: " + oldSettingsGuid + ", type: 3}\n";
            AssertEqual(expectedPrefab, File.ReadAllText(prefab), "second candidate applied; unmapped reference preserved");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static void TestAutoDetectorShaderFolders()
    {
        string root = CreateTempDir();
        try
        {
            string assets = Path.Combine(root, "Assets");
            string dummy = Path.Combine(assets, "Shader");
            string real = Path.Combine(assets, "TextMesh Pro", "Shaders");
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
            Directory.CreateDirectory(dummy);
            Directory.CreateDirectory(real);

            const string oldGuid1 = "11111111111111111111111111111111";
            const string oldGuid2 = "22222222222222222222222222222222";
            const string realGuid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string realGuid2 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

            WriteShader(
                dummy,
                "TextMeshPro_Distance Field",
                oldGuid1,
                "//DummyShaderTextExporter\nShader \"TextMeshPro/Distance Field\"\n{\n}\n");
            WriteShader(
                dummy,
                "TextMeshPro_Mobile_Distance Field",
                oldGuid2,
                "//DummyShaderTextExporter\nShader \"TextMeshPro/Mobile/Distance Field\"\n{\n}\n");
            WriteShader(
                real,
                "TMP_SDF",
                realGuid1,
                "Shader \"TextMeshPro/Distance Field\"\n{\n}\n");
            WriteShader(
                real,
                "TMP_SDF_Mobile",
                realGuid2,
                "Shader \"TextMeshPro/Mobile/Distance Field\"\n{\n}\n");

            string material = Path.Combine(assets, "Test.mat");
            File.WriteAllText(
                material,
                "m_Shader: {fileID: 4800000, guid: " + oldGuid1 + ", type: 3}\n" +
                "m_Mobile: {fileID: 4800000, guid: " + oldGuid2 + ", type: 3}\n");

            List<DetectedPackageSource> sources = PackageAutoDetector.DetectSources(root);
            AssertEqual(1, sources.Count, "only the dummy shader folder is a broken source");
            DetectedPackageSource source = sources[0];
            AssertEqual(Path.GetFullPath(dummy), source.BrokenPath, "dummy shader folder is broken source");
            AssertEqual(1, source.Candidates.Count, "one matching real shader folder");
            DetectedPackagePair pair = source.BestMatch;
            AssertEqual(Path.GetFullPath(real), pair.ActualPath, "real shader folder is actual target");
            AssertEqual(PackageMappingMode.FolderToFolder, pair.Mode, "shader folder mode");
            AssertTrue(pair.IsShaderPair, "pair is marked as shader pair");
            AssertEqual("shaders", pair.MatchedItemKind, "shader item kind");
            AssertEqual(2, pair.MatchCount, "two shader names matched");
            AssertEqual(2, pair.TotalScripts, "broken shader folder shader count");
            AssertEqual(100.0, pair.MatchPercentage, "shader coverage");
            AssertEqual(2, pair.ExactNamespaceMatchCount, "exact ShaderLab matches");
            AssertTrue(pair.SampleMatchedTypes.Contains("Shader \"TextMeshPro/Distance Field\""), "sample Distance Field");
            AssertTrue(
                pair.SampleMatchedTypes.Contains("Shader \"TextMeshPro/Mobile/Distance Field\""),
                "sample Mobile Distance Field");
            AssertTrue(
                sources.All(s => !Path.GetFullPath(real).Equals(s.BrokenPath, StringComparison.OrdinalIgnoreCase)),
                "real shader folder is never treated as a broken source");

            (int exitCode, string stdout, string stderr) = RunAppWithInput("y\ny\n", root);
            AssertEqual(0, exitCode, $"interactive shader auto exit code (stderr: {stderr})");
            AssertTrue(stdout.Contains("2/2 shaders matched", StringComparison.Ordinal), "shader stats displayed");
            AssertTrue(
                stdout.Contains(
                    "Samples: Shader \"TextMeshPro/Distance Field\", Shader \"TextMeshPro/Mobile/Distance Field\"",
                    StringComparison.Ordinal),
                $"shader samples displayed in confirmation prompt: {stdout}");
            string expected =
                "m_Shader: {fileID: 4800000, guid: " + realGuid1 + ", type: 3}\n" +
                "m_Mobile: {fileID: 4800000, guid: " + realGuid2 + ", type: 3}\n";
            AssertEqual(expected, File.ReadAllText(material), "shader GUIDs rewritten after confirmation");
        }
        finally
        {
            DeleteTempDir(root);
        }
    }

    private static (string Root, string Broken, string Actual, string Assets, string Prefab) CreateDetectedFolderProject()
    {
        string root = CreateTempDir();
        string assets = Path.Combine(root, "Assets");
        string broken = Path.Combine(assets, "Scripts", "MyPkg");
        string actual = Path.Combine(root, "Library", "PackageCache", "com.example.mypkg@1.0.0");
        Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(broken, "Runtime"));
        Directory.CreateDirectory(Path.Combine(actual, "Runtime"));

        WriteScript(Path.Combine(broken, "Runtime"), "InventoryPanel", "11111111111111111111111111111111", """
            namespace Game.UI;
            public sealed class InventoryPanel { }
            """);
        WriteScript(Path.Combine(broken, "Runtime"), "SettingsAsset", "22222222222222222222222222222222", """
            namespace Game.UI
            {
                public class SettingsAsset { }
            }
            """);
        WriteScript(Path.Combine(actual, "Runtime"), "InventoryPanel", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", """
            namespace Game.UI;
            public sealed class InventoryPanel { }
            """);
        WriteScript(Path.Combine(actual, "Runtime"), "SettingsAsset", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", """
            namespace Game.UI
            {
                public class SettingsAsset { }
            }
            """);

        string prefab = Path.Combine(assets, "Prefabs", "Test.prefab");
        Directory.CreateDirectory(Path.GetDirectoryName(prefab)!);
        File.WriteAllText(
            prefab,
            "m_Script: {fileID: 11500000, guid: 11111111111111111111111111111111, type: 3}\n" +
            "m_Settings: {fileID: 11500000, guid: 22222222222222222222222222222222, type: 3}\n");
        return (root, broken, actual, assets, prefab);
    }

    private static string FixtureDllPath => typeof(GlobalThing).Assembly.Location;

    private static void WriteScript(string directory, string name, string guid, string source)
    {
        string csPath = Path.Combine(directory, name + ".cs");
        File.WriteAllText(csPath, source);
        WriteMeta(csPath + ".meta", guid);
    }

    private static void WriteShader(string directory, string name, string guid, string source)
    {
        Directory.CreateDirectory(directory);
        string shaderPath = Path.Combine(directory, name + ".shader");
        File.WriteAllText(shaderPath, source);
        WriteMeta(shaderPath + ".meta", guid);
    }

    private static void CopyFixtureDll(string destinationDllPath, string guid)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationDllPath)!);
        File.Copy(FixtureDllPath, destinationDllPath, overwrite: true);
        WriteMeta(destinationDllPath + ".meta", guid);
    }

    private static void WriteMeta(string metaPath, string guid)
    {
        File.WriteAllText(metaPath, "fileFormatVersion: 2\nguid: " + guid + "\n");
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "PackageCorrectorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunApp(params string[] args)
    {
        TextWriter originalOut = Console.Out;
        TextWriter originalError = Console.Error;
        var outWriter = new StringWriter();
        var errorWriter = new StringWriter();

        try
        {
            Console.SetOut(outWriter);
            Console.SetError(errorWriter);
            int exitCode = PackageCorrectorApp.Run(args);
            return (exitCode, outWriter.ToString(), errorWriter.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunAppWithInput(
        string input,
        params string[] args)
    {
        TextWriter originalOut = Console.Out;
        TextWriter originalError = Console.Error;
        TextReader originalIn = Console.In;
        var outWriter = new StringWriter();
        var errorWriter = new StringWriter();

        try
        {
            Console.SetIn(new StringReader(input));
            Console.SetOut(outWriter);
            Console.SetError(errorWriter);
            int exitCode = PackageCorrectorApp.Run(args);
            return (exitCode, outWriter.ToString(), errorWriter.ToString());
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private static void AssertFileHasUtf8BomAndText(string path, string expectedText)
    {
        byte[] bytes = File.ReadAllBytes(path);
        byte[] preamble = Encoding.UTF8.GetPreamble();
        AssertTrue(bytes.AsSpan().StartsWith(preamble), "UTF-8 BOM preserved");
        string actual = Encoding.UTF8.GetString(bytes, preamble.Length, bytes.Length - preamble.Length);
        AssertEqual(expectedText, actual, "file content (including BOM and line endings)");
    }

    private static void AssertBytesEqual(byte[] expected, byte[] actual, string message)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
        {
            throw new Exception($"{message}: byte arrays differ");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception($"Assertion failed: {message}");
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"{message}: expected <{expected}>, actual <{actual}>");
        }
    }
}
