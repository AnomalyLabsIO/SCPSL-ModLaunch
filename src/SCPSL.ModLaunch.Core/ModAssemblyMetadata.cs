using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SCPSL.ModLaunch.Core;

public sealed record ModAssemblyMetadata
{
    internal static ModAssemblyMetadata Empty { get; } = new();

    public string? MelonName { get; init; }
    public string? MelonVersion { get; init; }
    public string? SupportedGameVersion { get; init; }
    private string? ComparisonExpressions { get; init; }

    /// <summary>Returns null when either the DLL declaration or the current game version is unavailable.</summary>
    public bool? SupportsGameVersion(string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(SupportedGameVersion) ||
            !Version.TryParse(gameVersion, out var current) || current.Build < 0 || current.Revision >= 0)
            return null;

        if (ComparisonExpressions is null)
            return MatchesGameVersion(SupportedGameVersion, current);

        return ComparisonExpressions.Split(',').Any(expression => MatchesGameVersion(expression, current));
    }

    internal static ModAssemblyMetadata Read(Stream stream)
    {
        if (stream.Length > int.MaxValue) return Empty;
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata) return Empty;
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly) return Empty;

            string? melonName = null;
            string? melonVersion = null;
            var gameVersions = new List<string>();
            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                try
                {
                    var attribute = metadata.GetCustomAttribute(handle);
                    switch (GetAttributeType(metadata, attribute.Constructor))
                    {
                        case ("MelonLoader", "MelonInfoAttribute") when melonVersion is null:
                            (melonName, melonVersion) = ReadMelonInfo(attribute);
                            break;
                        case ("Anomaly.Client.Api.Compatibility", "SupportedGameVersionAttribute"):
                            var args = attribute.DecodeValue(AttributeTypeProvider.Instance).FixedArguments;
                            if (args.Length == 1 && args[0].Type == AttributeType.String &&
                                args[0].Value is string version && !string.IsNullOrWhiteSpace(version))
                                gameVersions.Add(version);
                            break;
                    }
                }
                catch (BadImageFormatException)
                {
                    // Keep the rest of the assembly's metadata when one attribute is malformed.
                }
            }

            var declarations = gameVersions.Distinct(StringComparer.Ordinal).ToArray();
            return new()
            {
                MelonName = melonName,
                MelonVersion = melonVersion,
                SupportedGameVersion = declarations.Length == 0 ? null : string.Join(", ", declarations),
                // Commas cannot occur in any valid declaration. Keep invalid declarations visible without splitting
                // one malformed attribute into several apparently valid expressions.
                ComparisonExpressions = declarations.Length < 2
                    ? null : string.Join(',', declarations.Where(declaration => !declaration.Contains(',')))
            };
        }
        catch (BadImageFormatException) { return Empty; }
    }

    internal static string? ReadAssemblyMetadata(MetadataReader metadata, string key)
    {
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            try
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (GetAttributeType(metadata, attribute.Constructor) != ("System.Reflection", "AssemblyMetadataAttribute"))
                    continue;
                var args = attribute.DecodeValue(AttributeTypeProvider.Instance).FixedArguments;
                if (args.Length == 2 && args[0].Value is string name && name == key)
                    return args[1].Value as string;
            }
            catch (BadImageFormatException)
            {
                // A malformed optional label should not hide the numeric assembly version.
            }
        }
        return null;
    }

    private static bool MatchesGameVersion(string expression, Version current)
    {
        var versionText = expression.AsSpan().Trim();
        bool isPatchRange = !versionText.IsEmpty && versionText[^1] == '^';
        if (isPatchRange) versionText = versionText[..^1];

        // Anomaly accepts an exact numeric version or a trailing caret for the current minor's patch line.
        foreach (char character in versionText)
            if (character is not ('.' or (>= '0' and <= '9'))) return false;

        return Version.TryParse(versionText, out var declared) && declared.Build >= 0 && declared.Revision < 0 &&
            current.Major == declared.Major && current.Minor == declared.Minor &&
            (isPatchRange
                ? declared.Minor != int.MaxValue && current.Build >= declared.Build
                : declared.Build != int.MaxValue && current.Build == declared.Build);
    }

    private static (string? Name, string? Version) ReadMelonInfo(CustomAttribute attribute)
    {
        var args = attribute.DecodeValue(AttributeTypeProvider.Instance).FixedArguments;
        if (args.Length < 2 || args[0].Type != AttributeType.SystemType || args[1].Type != AttributeType.String)
            return (null, null);

        string name = args[1].Value as string ?? "UNKNOWN";
        if (args.Length == 5 && args[2].Type == AttributeType.String)
        {
            string? version = args[2].Value as string;
            return (name, string.IsNullOrEmpty(version) ? "1.0.0" : version);
        }

        if (args.Length is 7 or 8 && args[2].Value is int major && args[3].Value is int minor && args[4].Value is int revision)
        {
            string? identifier = args.Length == 8 ? args[5].Value as string : null;
            return (name, FormattableString.Invariant($"{major}.{minor}.{revision}{identifier}"));
        }

        return (null, null);
    }

    private static (string Namespace, string Name) GetAttributeType(MetadataReader metadata, EntityHandle constructor)
    {
        var declaringType = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default
        };
        var (ns, name) = declaringType.Kind switch
        {
            HandleKind.TypeReference => TypeName(metadata.GetTypeReference((TypeReferenceHandle)declaringType)),
            HandleKind.TypeDefinition => DefinitionName(metadata.GetTypeDefinition((TypeDefinitionHandle)declaringType)),
            _ => default
        };
        return (metadata.GetString(ns), metadata.GetString(name));

        static (StringHandle, StringHandle) TypeName(TypeReference type) => (type.Namespace, type.Name);
        static (StringHandle, StringHandle) DefinitionName(TypeDefinition type) => (type.Namespace, type.Name);
    }

    private enum AttributeType { Other, String, SystemType }

    private sealed class AttributeTypeProvider : ICustomAttributeTypeProvider<AttributeType>
    {
        internal static AttributeTypeProvider Instance { get; } = new();

        public AttributeType GetPrimitiveType(PrimitiveTypeCode typeCode) =>
            typeCode == PrimitiveTypeCode.String ? AttributeType.String : AttributeType.Other;
        public AttributeType GetSystemType() => AttributeType.SystemType;
        public bool IsSystemType(AttributeType type) => type == AttributeType.SystemType;
        public AttributeType GetSZArrayType(AttributeType elementType) => AttributeType.Other;
        public AttributeType GetTypeFromSerializedName(string name) => AttributeType.Other;
        public PrimitiveTypeCode GetUnderlyingEnumType(AttributeType type) => throw new BadImageFormatException("Unexpected enum in mod metadata.");

        public AttributeType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            return GetType(reader, type.Namespace, type.Name);
        }

        public AttributeType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            return GetType(reader, type.Namespace, type.Name);
        }

        private static AttributeType GetType(MetadataReader reader, StringHandle ns, StringHandle name) =>
            reader.StringComparer.Equals(ns, "System") && reader.StringComparer.Equals(name, "Type")
                ? AttributeType.SystemType : AttributeType.Other;
    }
}
