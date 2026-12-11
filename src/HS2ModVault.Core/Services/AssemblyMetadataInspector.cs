using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using HS2ModVault.Core.Models;

namespace HS2ModVault.Core.Services;

public static class AssemblyMetadataInspector
{
    public static PluginAssemblyInfo Inspect(
        string filePath,
        string rootPath,
        bool isDisabled,
        string normalizedDllName)
    {
        var fileInfo = new FileInfo(filePath);
        var relPath = Path.GetRelativePath(rootPath, filePath);
        string sha256 = string.Empty;
        bool isManaged = false;
        string? asmName = null;
        string? asmVersion = null;
        var pluginGuids = new List<string>();
        var pluginNames = new List<string>();
        var targetProcesses = new List<string>();
        string? inspectError = null;

        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            sha256 = Convert.ToHexString(SHA256.HashData(fs));
            fs.Position = 0;

            using var peReader = new PEReader(fs, PEStreamOptions.LeaveOpen);
            if (peReader.HasMetadata)
            {
                var reader = peReader.GetMetadataReader();
                if (reader.IsAssembly)
                {
                    isManaged = true;
                    var asmDef = reader.GetAssemblyDefinition();
                    asmName = reader.GetString(asmDef.Name);
                    asmVersion = asmDef.Version.ToString();

                    ExtractBepInExAttributes(reader, pluginGuids, pluginNames, targetProcesses);
                }
            }
        }
        catch (BadImageFormatException)
        {
            // Native DLL or non-PE binary; valid in BepInEx plugin folders (e.g., native deps)
            isManaged = false;
        }
        catch (Exception ex)
        {
            inspectError = $"{ex.GetType().Name}: {ex.Message}";
        }

        return new PluginAssemblyInfo(
            FilePath: filePath,
            RelativePath: relPath,
            FileName: fileInfo.Name,
            NormalizedDllName: normalizedDllName,
            SizeBytes: fileInfo.Exists ? fileInfo.Length : 0,
            IsDisabled: isDisabled,
            Sha256: sha256,
            IsManaged: isManaged,
            AssemblyName: asmName,
            AssemblyVersion: asmVersion,
            PluginGuids: pluginGuids,
            PluginNames: pluginNames,
            TargetProcesses: targetProcesses,
            InspectError: inspectError
        );
    }

    private static void ExtractBepInExAttributes(
        MetadataReader reader,
        List<string> pluginGuids,
        List<string> pluginNames,
        List<string> targetProcesses)
    {
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var typeDef = reader.GetTypeDefinition(typeHandle);
            foreach (var attrHandle in typeDef.GetCustomAttributes())
            {
                var attr = reader.GetCustomAttribute(attrHandle);
                var attrTypeName = ResolveAttributeTypeName(reader, attr);
                if (attrTypeName is null)
                    continue;

                if (attrTypeName is "BepInPlugin" or "BepInPluginAttribute")
                {
                    var args = ReadFixedStringArgs(reader, attr.Value, 3);
                    if (args.Count >= 1 && !string.IsNullOrWhiteSpace(args[0]))
                    {
                        if (!pluginGuids.Contains(args[0]!, StringComparer.OrdinalIgnoreCase))
                            pluginGuids.Add(args[0]!);
                    }
                    if (args.Count >= 2 && !string.IsNullOrWhiteSpace(args[1]))
                    {
                        if (!pluginNames.Contains(args[1]!, StringComparer.OrdinalIgnoreCase))
                            pluginNames.Add(args[1]!);
                    }
                }
                else if (attrTypeName is "BepInProcess" or "BepInProcessAttribute")
                {
                    var args = ReadFixedStringArgs(reader, attr.Value, 1);
                    if (args.Count >= 1 && !string.IsNullOrWhiteSpace(args[0]))
                    {
                        if (!targetProcesses.Contains(args[0]!, StringComparer.OrdinalIgnoreCase))
                            targetProcesses.Add(args[0]!);
                    }
                }
            }
        }
    }

    private static string? ResolveAttributeTypeName(MetadataReader reader, CustomAttribute attr)
    {
        if (attr.Constructor.Kind == HandleKind.MemberReference)
        {
            var memberRef = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
            if (memberRef.Parent.Kind == HandleKind.TypeReference)
            {
                var typeRef = reader.GetTypeReference((TypeReferenceHandle)memberRef.Parent);
                return reader.GetString(typeRef.Name);
            }
            if (memberRef.Parent.Kind == HandleKind.TypeDefinition)
            {
                var typeDef = reader.GetTypeDefinition((TypeDefinitionHandle)memberRef.Parent);
                return reader.GetString(typeDef.Name);
            }
        }
        else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var methodDef = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
            var typeDef = reader.GetTypeDefinition(methodDef.GetDeclaringType());
            return reader.GetString(typeDef.Name);
        }

        return null;
    }

    private static List<string?> ReadFixedStringArgs(MetadataReader reader, BlobHandle valueHandle, int count)
    {
        var results = new List<string?>(count);
        try
        {
            var blob = reader.GetBlobReader(valueHandle);
            if (blob.Length < 2 || blob.ReadUInt16() != 0x0001)
                return results;

            for (int i = 0; i < count && blob.RemainingBytes > 0; i++)
            {
                results.Add(blob.ReadSerializedString());
            }
        }
        catch
        {
            // Ignore malformed custom attribute blobs
        }

        return results;
    }
}