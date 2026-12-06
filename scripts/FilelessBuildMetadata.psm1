# Read assembly metadata without loading a cross-compiled ARM64 assembly into the host runtime.
if (-not ('NianBuildMetadata' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

public static class NianBuildMetadata {
    public static bool HasKey(string path, string key) {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes()) {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var member = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (reader.GetString(type.Namespace) != "System.Reflection" || reader.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException("Invalid metadata attribute.");
            if (blob.ReadSerializedString() == key) return true;
        }
        return false;
    }
    public static bool HasExactlyOne(string path, string key, string value) {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        int matches = 0;
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes()) {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var member = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (reader.GetString(type.Namespace) != "System.Reflection" || reader.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException("Invalid metadata attribute.");
            if (blob.ReadSerializedString() == key) {
                var found = blob.ReadSerializedString();
                if (found != value) return false;
                matches++;
            }
        }
        return matches == 1;
    }
}
'@
}
function Assert-NianBuildMetadata([string]$Assembly, [string]$Key, [string]$Value) {
    if (-not [NianBuildMetadata]::HasExactlyOne([IO.Path]::GetFullPath($Assembly), $Key, $Value)) {
        throw "Missing or mismatched build metadata: $Key"
    }
}
function Assert-NianDeviceBuildIdentity {
    param([Parameter(Mandatory)][string]$Assembly,
          [Parameter(Mandatory)][string]$BuildId,
          [Parameter(Mandatory)][ValidateSet('Host','Peer')][string]$Role)
    if ($BuildId -cnotmatch '^[0-9A-F]{64}$' -or $Role -cnotin @('Host','Peer')) { throw 'Invalid device build identity.' }
    Assert-NianBuildMetadata -Assembly $Assembly -Key 'NianDevicePackageBuildId' -Value $BuildId
    Assert-NianBuildMetadata -Assembly $Assembly -Key 'NianDevicePackageRole' -Value $Role
}
function Assert-NianConsumerBuildIdentity {
    param([Parameter(Mandatory)][string]$Assembly,
          [Parameter(Mandatory)][string]$BuildId,
          [Parameter(Mandatory)][ValidateSet('Host','Peer')][string]$Role)
    Assert-NianDeviceBuildIdentity -Assembly $Assembly -BuildId $BuildId -Role $Role
    Assert-NianBuildMetadata -Assembly $Assembly -Key 'NianProductBuild' -Value 'true'
    foreach ($key in @('NianProductQaId','NianProductQaRoot')) {
        if ([NianBuildMetadata]::HasKey([IO.Path]::GetFullPath($Assembly), $key)) { throw "QA metadata is not allowed: $key" }
    }
}
Export-ModuleMember -Function Assert-NianBuildMetadata, Assert-NianDeviceBuildIdentity, Assert-NianConsumerBuildIdentity
