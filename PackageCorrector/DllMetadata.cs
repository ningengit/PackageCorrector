using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace PackageCorrector;

public sealed record DllTypeDefinition(string Namespace, string Name);

/// <summary>
/// Reads defined type names directly from a managed .dll using System.Reflection.Metadata.
/// Uses only the shared framework, so it is dependency-free and Native AOT compatible.
/// </summary>
public static class DllMetadataReader
{
    public static List<DllTypeDefinition> ReadTypes(string dllPath)
    {
        using FileStream stream = new(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var peReader = new PEReader(stream);

        if (!peReader.HasMetadata)
        {
            throw new BadImageFormatException($"File is not a managed .NET assembly: '{dllPath}'");
        }

        MetadataReader reader = peReader.GetMetadataReader();
        var types = new List<DllTypeDefinition>();

        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            TypeDefinition type = reader.GetTypeDefinition(handle);
            if (type.IsNested)
            {
                continue;
            }

            string name = reader.GetString(type.Name);
            if (name.Length == 0 || name[0] == '<')
            {
                // Skip <Module> and compiler-generated top-level types.
                continue;
            }

            string ns = reader.GetString(type.Namespace);
            types.Add(new DllTypeDefinition(ns, name));
        }

        return types;
    }
}
