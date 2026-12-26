using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mofumofu.PluginProtocol;

/// <summary>
/// 宿主与工作进程共用的插件入口程序集解析规则（两侧必须一致，否则宿主校验的 DLL 与工作进程加载的 DLL 可能不同）。
/// 优先使用打包约定的 extension.dll；缺失时只接受元数据里确实包含 IMofuPlugin 实现程序集候选的 DLL，
/// 跳过依赖 / 框架程序集，绝不按文件名排序随便拿一个 *.dll 充数。
/// </summary>
public static class PluginAssemblyResolver
{
    private static readonly string[] SharedAssemblyPrefixes =
    {
        "System", "Microsoft.", "Mofumofu.ExtensionAPI", "Mofumofu.PluginProtocol", "Mofumofu.PluginHost",
        "Mofumofu.Launcher", "MofuCore", "NekoUI", "Avalonia",
    };

    /// <summary>解析插件目录里的入口程序集绝对路径；找不到含 IMofuPlugin 实现的程序集时返回 null。</summary>
    public static string? Resolve(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string fullDirectory;
        string[] files;
        try
        {
            fullDirectory = Path.GetFullPath(directory);
            if (!Directory.Exists(fullDirectory)) return null;
            files = Directory.GetFiles(fullDirectory, "*.dll", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return null;
        }

        // 1) 标准打包布局：extension.dll 永远优先（大小写不敏感匹配，兼容 Windows / 跨平台拷贝产物）。
        string? preferred = files.FirstOrDefault(path =>
            Path.GetFileName(path).Equals("extension.dll", StringComparison.OrdinalIgnoreCase));
        if (preferred is not null) return Path.GetFullPath(preferred);

        // 2) 列举顺序按文件名固定（不依赖文件系统返回顺序），逐个用元数据确认是否实现 IMofuPlugin。
        foreach (string path in files
                     .Where(path => IsSharedAssemblyName(Path.GetFileNameWithoutExtension(path)) == false)
                     .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                     .ThenBy(path => Path.GetFileName(path), StringComparer.Ordinal))
        {
            bool? containsPlugin = AssemblyDeclaresPluginEntry(path);
            if (containsPlugin == true) return Path.GetFullPath(path);
        }

        return null;
    }

    private static bool IsSharedAssemblyName(string name)
    {
        foreach (string prefix in SharedAssemblyPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return name is "netstandard" or "mscorlib";
    }

    /// <summary>
    /// 只读 PE 元数据判断程序集是否声明了非抽象、实现了 Mofumofu.ExtensionAPI.IMofuPlugin 的类型。
    /// 不加载程序集、不执行任何插件代码；不是托管程序集 / 元数据损坏时返回 false（视为非插件入口）。
    /// </summary>
    internal static bool? AssemblyDeclaresPluginEntry(string assemblyPath)
    {
        if (!TryReadHasPluginEntry(assemblyPath, out bool hasEntry)) return null;
        return hasEntry;
    }

    private static bool TryReadHasPluginEntry(string assemblyPath, out bool hasEntry)
    {
        hasEntry = false;
        try
        {
            using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return true;
            MetadataReader reader = pe.GetMetadataReader();

            var direct = new HashSet<TypeDefinitionHandle>();
            var baseTypes = new Dictionary<TypeDefinitionHandle, TypeDefinitionHandle>();
            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                TypeDefinition type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.Interface) != 0) continue;

                foreach (InterfaceImplementationHandle implementationHandle in type.GetInterfaceImplementations())
                {
                    InterfaceImplementation implementation = reader.GetInterfaceImplementation(implementationHandle);
                    if (IsMofuPluginInterface(reader, implementation.Interface))
                    {
                        direct.Add(handle);
                        break;
                    }
                }

                EntityHandle baseType = type.BaseType;
                if (!baseType.IsNil && baseType.Kind == HandleKind.TypeDefinition)
                {
                    baseTypes[handle] = (TypeDefinitionHandle)baseType;
                }
            }

            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                TypeDefinition type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & (TypeAttributes.Interface | TypeAttributes.Abstract)) != 0) continue;
                if (direct.Contains(handle) || InheritsFrom(baseTypes, direct, handle))
                {
                    hasEntry = true;
                    return true;
                }
            }
            return true;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool InheritsFrom(
        Dictionary<TypeDefinitionHandle, TypeDefinitionHandle> baseTypes,
        HashSet<TypeDefinitionHandle> direct,
        TypeDefinitionHandle start)
    {
        TypeDefinitionHandle current = start;
        for (int depth = 0; depth < 64; depth++)
        {
            if (!baseTypes.TryGetValue(current, out TypeDefinitionHandle parent)) return false;
            if (direct.Contains(parent)) return true;
            current = parent;
        }
        return false;
    }

    private static bool IsMofuPluginInterface(MetadataReader reader, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeReference:
            {
                TypeReference reference = reader.GetTypeReference((TypeReferenceHandle)handle);
                return reader.StringComparer.Equals(reference.Name, "IMofuPlugin")
                       && reader.StringComparer.Equals(reference.Namespace, "Mofumofu.ExtensionAPI");
            }
            case HandleKind.TypeDefinition:
            {
                TypeDefinition definition = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                return reader.StringComparer.Equals(definition.Name, "IMofuPlugin")
                       && reader.StringComparer.Equals(definition.Namespace, "Mofumofu.ExtensionAPI");
            }
            default:
                return false;
        }
    }
}
