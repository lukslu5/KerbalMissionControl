using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace KspMissionControl.E2ETests.Infrastructure;

public sealed record KspAssemblyDepInfo(string Name, int Major, int Minor, int Revision);

public sealed record DefinedTypeInfo(
    string FullName,
    string? BaseType,
    IReadOnlyList<string> Attributes,
    IReadOnlyList<string> MethodNames);

public sealed record AssemblyInspectionReport
{
    public string FilePath { get; init; } = string.Empty;
    public string AssemblyName { get; init; } = string.Empty;
    public Version? AssemblyVersion { get; init; }
    public string MetadataVersion { get; init; } = string.Empty;
    public string? TargetFramework { get; init; }
    public IReadOnlyList<string> AssemblyReferences { get; init; } = [];
    public IReadOnlyList<KspAssemblyDepInfo> KspAssemblyDependencies { get; init; } = [];
    public IReadOnlyList<DefinedTypeInfo> DefinedTypes { get; init; } = [];
    public IReadOnlyList<string> TypeReferences { get; init; } = [];
    public IReadOnlyList<string> MemberReferences { get; init; } = [];
    public IReadOnlyList<string> PInvokeImports { get; init; } = [];
    public IReadOnlyList<string> UserStrings { get; init; } = [];
}

public static class AssemblyInspector
{
    private static readonly HashSet<string> ForbiddenBclOrModDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Buffers.dll",
        "System.Memory.dll",
        "System.Text.Json.dll",
        "System.Runtime.CompilerServices.Unsafe.dll",
        "System.Numerics.Vectors.dll",
        "System.Threading.Tasks.Extensions.dll",
        "System.IO.Compression.dll",
        "System.IO.Compression.FileSystem.dll",
        "Newtonsoft.Json.dll",
        "0Harmony.dll",
        "ClickThroughBlocker.dll",
        "ToolbarControl.dll",
        "mscorlib.dll",
        "System.Core.dll"
    };

    private static readonly string[] ForbiddenCompanionRuntimePrefixes =
    [
        "openvino",
        "onnxruntime",
        "sherpa",
        "naudio",
        "espeak"
    ];

    public static AssemblyInspectionReport Inspect(string assemblyPath)
    {
        using var fs = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var peReader = new PEReader(fs);
        var mr = peReader.GetMetadataReader();

        var asmDef = mr.GetAssemblyDefinition();
        var asmName = mr.GetString(asmDef.Name);
        var asmVer = asmDef.Version;
        var metadataVersion = mr.MetadataVersion;

        var asmRefs = new List<string>();
        foreach (var h in mr.AssemblyReferences)
        {
            var r = mr.GetAssemblyReference(h);
            asmRefs.Add(mr.GetString(r.Name));
        }

        var typeRefs = new List<string>();
        foreach (var h in mr.TypeReferences)
        {
            var tr = mr.GetTypeReference(h);
            var ns = mr.GetString(tr.Namespace);
            var n = mr.GetString(tr.Name);
            typeRefs.Add(string.IsNullOrEmpty(ns) ? n : $"{ns}.{n}");
        }

        var memberRefs = new List<string>();
        foreach (var h in mr.MemberReferences)
        {
            var m = mr.GetMemberReference(h);
            var parent = ResolveEntityName(mr, m.Parent);
            var name = mr.GetString(m.Name);
            memberRefs.Add(string.IsNullOrEmpty(parent) ? name : $"{parent}.{name}");
        }

        var typeProvider = new MinimalCustomAttributeTypeProvider();
        string? targetFramework = null;
        var kspDeps = new List<KspAssemblyDepInfo>();

        foreach (var caHandle in asmDef.GetCustomAttributes())
        {
            var ca = mr.GetCustomAttribute(caHandle);
            var attrTypeName = ResolveAttributeTypeName(mr, ca.Constructor);
            if (attrTypeName.EndsWith("TargetFrameworkAttribute", StringComparison.Ordinal))
            {
                try
                {
                    var decoded = ca.DecodeValue(typeProvider);
                    if (decoded.FixedArguments.Length > 0 && decoded.FixedArguments[0].Value is string tfm)
                        targetFramework = tfm;
                }
                catch { /* fallback */ }
            }
            else if (attrTypeName.EndsWith("KSPAssemblyDependency", StringComparison.Ordinal))
            {
                try
                {
                    var decoded = ca.DecodeValue(typeProvider);
                    var depName = decoded.FixedArguments.Length >= 1 ? decoded.FixedArguments[0].Value?.ToString() ?? "" : "";
                    int maj = decoded.FixedArguments.Length >= 2 && decoded.FixedArguments[1].Value is int m1 ? m1 : 0;
                    int min = decoded.FixedArguments.Length >= 3 && decoded.FixedArguments[2].Value is int m2 ? m2 : 0;
                    int rev = decoded.FixedArguments.Length >= 4 && decoded.FixedArguments[3].Value is int m3 ? m3 : 0;
                    if (!string.IsNullOrEmpty(depName))
                        kspDeps.Add(new KspAssemblyDepInfo(depName, maj, min, rev));
                }
                catch { /* fallback */ }
            }
        }

        var definedTypes = new List<DefinedTypeInfo>();
        var pinvokes = new List<string>();

        foreach (var tdHandle in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(tdHandle);
            var ns = mr.GetString(td.Namespace);
            var name = mr.GetString(td.Name);
            if (name == "<Module>") continue;

            var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            var baseType = td.BaseType.IsNil ? null : ResolveEntityName(mr, td.BaseType);

            var attrs = new List<string>();
            foreach (var caHandle in td.GetCustomAttributes())
            {
                var ca = mr.GetCustomAttribute(caHandle);
                attrs.Add(ResolveAttributeTypeName(mr, ca.Constructor));
            }

            var methods = new List<string>();
            foreach (var mdHandle in td.GetMethods())
            {
                var md = mr.GetMethodDefinition(mdHandle);
                var mName = mr.GetString(md.Name);
                methods.Add(mName);

                var import = md.GetImport();
                if (!import.Module.IsNil)
                {
                    var modRef = mr.GetModuleReference(import.Module);
                    var modName = mr.GetString(modRef.Name);
                    var entryName = mr.GetString(import.Name);
                    pinvokes.Add($"{modName}!{entryName}");
                }
            }

            definedTypes.Add(new DefinedTypeInfo(fullName, baseType, attrs, methods));
        }

        var userStrings = new List<string>();
        if (mr.GetHeapSize(HeapIndex.UserString) > 1)
        {
            var usHandle = MetadataTokens.UserStringHandle(1);
            int safety = 0;
            while (!usHandle.IsNil && safety++ < 20000)
            {
                var s = mr.GetUserString(usHandle);
                if (!string.IsNullOrEmpty(s))
                    userStrings.Add(s);
                usHandle = mr.GetNextHandle(usHandle);
            }
        }

        return new AssemblyInspectionReport
        {
            FilePath = assemblyPath,
            AssemblyName = asmName,
            AssemblyVersion = asmVer,
            MetadataVersion = metadataVersion,
            TargetFramework = targetFramework,
            AssemblyReferences = asmRefs.Distinct(StringComparer.Ordinal).ToArray(),
            KspAssemblyDependencies = kspDeps,
            DefinedTypes = definedTypes,
            TypeReferences = typeRefs.Distinct(StringComparer.Ordinal).ToArray(),
            MemberReferences = memberRefs.Distinct(StringComparer.Ordinal).ToArray(),
            PInvokeImports = pinvokes.Distinct(StringComparer.Ordinal).ToArray(),
            UserStrings = userStrings
        };
    }

    public static IReadOnlyList<string> FindDuplicateSystemOrModDlls(string gameDataModDir, string kspManagedDir)
    {
        if (!Directory.Exists(gameDataModDir))
            return [];

        var kspManagedDlls = Directory.Exists(kspManagedDir)
            ? Directory.GetFiles(kspManagedDir, "*.dll", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => n is not null)
                .Cast<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var violations = new List<string>();
        foreach (var dllPath in Directory.EnumerateFiles(gameDataModDir, "*.dll", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(gameDataModDir, dllPath);
            var segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s => s.Equals("PluginData", StringComparison.OrdinalIgnoreCase)))
                continue;

            var fileName = Path.GetFileName(dllPath);
            bool isForbiddenRuntime = ForbiddenCompanionRuntimePrefixes.Any(prefix =>
                fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (ForbiddenBclOrModDlls.Contains(fileName) || kspManagedDlls.Contains(fileName) || isForbiddenRuntime)
                violations.Add(rel);
        }

        return violations;
    }

    private static string ResolveAttributeTypeName(MetadataReader mr, EntityHandle ctorHandle)
    {
        if (ctorHandle.Kind == HandleKind.MemberReference)
        {
            var m = mr.GetMemberReference((MemberReferenceHandle)ctorHandle);
            return ResolveEntityName(mr, m.Parent);
        }
        if (ctorHandle.Kind == HandleKind.MethodDefinition)
        {
            var md = mr.GetMethodDefinition((MethodDefinitionHandle)ctorHandle);
            var td = mr.GetTypeDefinition(md.GetDeclaringType());
            var ns = mr.GetString(td.Namespace);
            var name = mr.GetString(td.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        return string.Empty;
    }

    private static string ResolveEntityName(MetadataReader mr, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeReference:
                var tr = mr.GetTypeReference((TypeReferenceHandle)handle);
                var trNs = mr.GetString(tr.Namespace);
                var trName = mr.GetString(tr.Name);
                return string.IsNullOrEmpty(trNs) ? trName : $"{trNs}.{trName}";
            case HandleKind.TypeDefinition:
                var td = mr.GetTypeDefinition((TypeDefinitionHandle)handle);
                var tdNs = mr.GetString(td.Namespace);
                var tdName = mr.GetString(td.Name);
                return string.IsNullOrEmpty(tdNs) ? tdName : $"{tdNs}.{tdName}";
            case HandleKind.TypeSpecification:
                return "GenericType";
            default:
                return string.Empty;
        }
    }

    private sealed class MinimalCustomAttributeTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            ResolveEntityName(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            ResolveEntityName(reader, handle);
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => type == "System.Type";
    }
}
