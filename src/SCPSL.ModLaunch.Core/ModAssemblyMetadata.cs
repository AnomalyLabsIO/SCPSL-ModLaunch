using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SCPSL.ModLaunch.Core;

public enum MelonVersionCheck { Exact, SemVer }

public readonly record struct ModGameVersionSupport(string? Melon, bool? MelonMatch, string? Anomaly, bool? AnomalyMatch)
{
    public string? Display => Melon == null || Melon == Anomaly ? Anomaly :
        Anomaly == null ? Melon : $"{Melon} & {Anomaly}";

    // Alternatives within a family are ORed. A known mismatch in either
    // family remains visible even when the other cannot be evaluated.
    public bool? Compatible => Melon == null ? AnomalyMatch : Anomaly == null ? MelonMatch : MelonMatch & AnomalyMatch;
}

public sealed record ModAssemblyMetadata
{
    internal static ModAssemblyMetadata Empty { get; } = new();

    public string? MelonName { get; init; }
    public string? MelonVersion { get; init; }
    private string[] AnomalyVersions { get; init; } = [];
    private MelonGameVersionRange[] MelonVersions { get; init; } = [];
    public string? SupportedGameVersion
    {
        get => GameVersionSupport(null, MelonVersionCheck.SemVer).Display;
        init => AnomalyVersions = string.IsNullOrWhiteSpace(value) ? [] : [value];
    }

    // A fresh directory scan should compare equal to the previous mod snapshot.
    public bool Equals(ModAssemblyMetadata? other) => other != null && MelonName == other.MelonName &&
        MelonVersion == other.MelonVersion && AnomalyVersions.SequenceEqual(other.AnomalyVersions) &&
        MelonVersions.SequenceEqual(other.MelonVersions);

    public override int GetHashCode() => HashCode.Combine(MelonName, MelonVersion, SupportedGameVersion);

    /// <summary>Returns null when either the DLL declaration or the current game version is unavailable.</summary>
    public bool? SupportsGameVersion(string? gameVersion) => GameVersionSupport(gameVersion, MelonVersionCheck.SemVer).Compatible;

    public ModGameVersionSupport GameVersionSupport(string? gameVersion, MelonVersionCheck? check)
    {
        string? melon = null, anomaly = null;
        bool? melonMatch = null, anomalyMatch = null;
        if (MelonVersions.Length != 0)
        {
            bool universal = MelonVersions.Any(range => range.Definition.Length == 0);
            bool ranges = check == MelonVersionCheck.SemVer;
            melon = universal ? "Any" : string.Join(" or ", MelonVersions.Select(range =>
                ranges ? range.Display : range.Definition).Distinct(StringComparer.Ordinal));
            // Upstream 0.7.5 and older Standalone builds compare the original strings.
            if (check != null && !string.IsNullOrWhiteSpace(gameVersion))
                melonMatch = universal || MelonVersions.Any(range => ranges
                    ? range.Matches(gameVersion) : range.Definition == gameVersion);
        }

        if (AnomalyVersions.Length != 0)
        {
            anomaly = string.Join(", ", AnomalyVersions);
            if (Version.TryParse(gameVersion, out var current) && current.Build >= 0 && current.Revision < 0)
                anomalyMatch = AnomalyVersions.Any(expression => MatchesGameVersion(expression, current));
        }

        return new(melon, melonMatch, anomaly, anomalyMatch);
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
            var anomalyVersions = new List<string>();
            var melonVersions = new List<string>();
            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                try
                {
                    var attribute = metadata.GetCustomAttribute(handle);
                    var type = GetAttributeType(metadata, attribute.Constructor);
                    switch (type)
                    {
                        case ("MelonLoader", "MelonInfoAttribute") when melonVersion is null:
                            (melonName, melonVersion) = ReadMelonInfo(attribute);
                            break;
                        case ("MelonLoader", "MelonGameVersionAttribute"):
                        case ("Anomaly.Client.Api.Compatibility", "SupportedGameVersionAttribute"):
                            var args = attribute.DecodeValue(AttributeTypeProvider.Instance).FixedArguments;
                            if (args.Length != 1 || args[0].Type != AttributeType.String) break;
                            var version = args[0].Value as string;
                            if (type.Namespace == "MelonLoader")
                                melonVersions.Add(version ?? "");
                            else if (!string.IsNullOrWhiteSpace(version))
                                anomalyVersions.Add(version);
                            break;
                    }
                }
                catch (BadImageFormatException)
                {
                    // Keep the rest of the assembly's metadata when one attribute is malformed.
                }
            }

            return new()
            {
                MelonName = melonName,
                MelonVersion = melonVersion,
                // Each attribute is one alternative, even if its interval contains commas.
                AnomalyVersions = anomalyVersions.Distinct(StringComparer.Ordinal).ToArray(),
                MelonVersions = melonVersions.Distinct(StringComparer.Ordinal).Select(value => new MelonGameVersionRange(value)).ToArray()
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
