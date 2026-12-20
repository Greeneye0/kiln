#:property PublishAot=false
#:property NuGetAudit=false
#:property DisableTransitiveFrameworkReferenceDownloads=true
#:property RestoreSources=$(MSBuildThisFileDirectory)
// SPDX-License-Identifier: MIT
// release_guard.py supplies only the reference DLLs of the checked copy. Read metadata without loading
// the assemblies or resolving their dependencies. See managed/Directory.Build.targets and KilnManifestTask.
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

var rows = new Dictionary<string, object>();
foreach (var path in Directory.EnumerateFiles(args[0], "*.dll"))
{
    string file = Path.GetFileName(path);
    try
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        if (pe.PEHeaders.SectionHeaders.Any(s => (long)s.PointerToRawData + s.SizeOfRawData > stream.Length))
            throw new BadImageFormatException("Truncated PE section");
        var md = pe.GetMetadataReader();
        var assembly = md.GetAssemblyDefinition();
        var values = new Dictionary<string, string?>();
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = md.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = md.GetTypeReference((TypeReferenceHandle)parent);
            if (!md.StringComparer.Equals(type.Namespace, "System.Reflection")) continue;
            string name = md.GetString(type.Name);
            if (name is not ("AssemblyMetadataAttribute" or "AssemblyInformationalVersionAttribute")) continue;
            var blob = md.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException("Invalid attribute prolog");
            if (name == "AssemblyInformationalVersionAttribute")
                values.Add("InformationalVersion", blob.ReadSerializedString());
            else if (blob.ReadSerializedString() is string key && key is "Kiln.Build" or "Kiln.BuildCreated")
                values.Add(key, blob.ReadSerializedString());
        }
        if (file == "Kiln.Api.dll")
        {
            var mods = md.TypeDefinitions.Select(md.GetTypeDefinition).Single(t =>
                md.StringComparer.Equals(t.Namespace, "Kiln") && md.StringComparer.Equals(t.Name, "Mods"));
            var field = mods.GetFields().Select(md.GetFieldDefinition).Single(f => md.StringComparer.Equals(f.Name, "ApiVersion"));
            var constant = md.GetConstant(field.GetDefaultValue());
            if (!field.Attributes.HasFlag(FieldAttributes.Literal) || constant.TypeCode != ConstantTypeCode.String)
                throw new BadImageFormatException("Expected const string Kiln.Mods.ApiVersion");
            var blob = md.GetBlobReader(constant.Value);
            values.Add("ApiVersion", blob.ReadUTF16(blob.Length));
        }
        values.Add("Name", md.GetString(assembly.Name));
        values.Add("Version", assembly.Version.ToString());
        rows.Add(file, values);
    }
    catch (Exception error) when (error is BadImageFormatException or InvalidOperationException or ArgumentException)
    {
        rows.Add(file, new { Error = error.Message });
    }
}
File.WriteAllText(Path.Combine(args[0], "metadata.json"), JsonSerializer.Serialize(rows));
