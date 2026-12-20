using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace MofuCore.Tools;

/// <summary>可从客户端 jar 解包的内容类别。</summary>
[Flags]
public enum VanillaAssetKind
{
    None = 0,
    ItemTexture = 1,
    ItemModel = 2,
    BlockTexture = 4,
    BlockModel = 8,
    Language = 16,
}

/// <summary>本机扫描到的一个版本对应的可用客户端 jar。</summary>
public sealed class VanillaVersionJar
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string JarPath { get; init; } = string.Empty;

    public long Size { get; init; }

    public string InheritedFrom { get; init; } = string.Empty;

    public override string ToString() => Name;
}

/// <summary>物品库 / 解包目录里的一条可搜索条目：物品或方块，以及它可用的贴图与模型路径。</summary>
public sealed class VanillaAssetEntry
{
    public string Id { get; init; } = string.Empty;

    /// <summary>item 或 block。</summary>
    public string Kind { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string TexturePath { get; init; } = string.Empty;

    public string ModelPath { get; init; } = string.Empty;

    public bool HasTexture => TexturePath.Length > 0;

    public bool HasModel => ModelPath.Length > 0;

    public bool IsItem => Kind == "item";
}

/// <summary>解包结果统计。</summary>
public sealed class VanillaExtractResult
{
    public int Added { get; set; }

    public int Textures { get; set; }

    public int Models { get; set; }

    public int LanguageFiles { get; set; }

    public int Skipped { get; set; }

    public bool Truncated { get; set; }

    public List<string> Warnings { get; } = [];
}

/// <summary>
/// 读取 Minecraft 版本 client jar 里的原版资源：扫描物品 / 方块目录、按 ID 与名称搜索、
/// 提取贴图、模型（含模型引用的贴图）与语言文件。全部为纯逻辑，便于单测。
/// </summary>
public sealed class VanillaCatalog : IDisposable
{
    private const string AssetsPrefix = "assets/minecraft/";
    private const string TextureItemPrefix = AssetsPrefix + "textures/item/";
    private const string TextureBlockPrefix = AssetsPrefix + "textures/block/";
    private const string ModelItemPrefix = AssetsPrefix + "models/item/";
    private const string ModelBlockPrefix = AssetsPrefix + "models/block/";
    private const string LangPrefix = AssetsPrefix + "lang/";
    private const int CacheLimit = 600;

    private readonly List<VanillaAssetEntry> _entries;
    private readonly List<string> _languages;
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheLock = new();
    private readonly object _archiveLock = new();
    private FileStream? _jarStream;
    private ZipArchive? _jarArchive;

    private VanillaCatalog(
        string jarPath,
        List<VanillaAssetEntry> entries,
        List<string> languages,
        int itemTextureCount,
        int itemModelCount,
        int blockTextureCount,
        int blockModelCount)
    {
        JarPath = jarPath;
        _entries = entries;
        _languages = languages;
        ItemTextureCount = itemTextureCount;
        ItemModelCount = itemModelCount;
        BlockTextureCount = blockTextureCount;
        BlockModelCount = blockModelCount;
    }

    public string JarPath { get; }

    public IReadOnlyList<VanillaAssetEntry> Entries => _entries;

    public IReadOnlyList<string> Languages => _languages;

    public int ItemTextureCount { get; }

    public int ItemModelCount { get; }

    public int BlockTextureCount { get; }

    public int BlockModelCount { get; }

    public int ItemCount => _entries.Count(entry => entry.IsItem);

    public int BlockCount => _entries.Count(entry => !entry.IsItem);

    public bool HasAssets => _entries.Count > 0 || _languages.Count > 0;

    public bool HasLanguage(string code) =>
        _languages.Any(item => string.Equals(item, code, StringComparison.OrdinalIgnoreCase));

    public int CountFor(VanillaAssetKind kind) => kind switch
    {
        VanillaAssetKind.ItemTexture => ItemTextureCount,
        VanillaAssetKind.ItemModel => ItemModelCount,
        VanillaAssetKind.BlockTexture => BlockTextureCount,
        VanillaAssetKind.BlockModel => BlockModelCount,
        VanillaAssetKind.Language => (HasLanguage("zh_cn") ? 1 : 0) + (HasLanguage("en_us") ? 1 : 0),
        _ => 0,
    };

    public static VanillaCatalog Open(string jarPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jarPath))
        {
            throw new InvalidOperationException("未指定客户端 jar。");
        }

        string full = Path.GetFullPath(jarPath.Trim());
        if (!File.Exists(full))
        {
            throw new InvalidOperationException("找不到客户端 jar：" + jarPath);
        }

        HashSet<string> itemTextures = new(StringComparer.Ordinal);
        HashSet<string> blockTextures = new(StringComparer.Ordinal);
        HashSet<string> itemModels = new(StringComparer.Ordinal);
        HashSet<string> blockModels = new(StringComparer.Ordinal);
        List<string> languages = [];

        using FileStream stream = new(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        using ZipArchive archive = OpenArchive(stream, full);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0 || name.EndsWith('/'))
            {
                continue;
            }

            if (name.StartsWith(TextureItemPrefix, StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                itemTextures.Add(name[TextureItemPrefix.Length..^4]);
            }
            else if (name.StartsWith(TextureBlockPrefix, StringComparison.OrdinalIgnoreCase) &&
                     name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                blockTextures.Add(name[TextureBlockPrefix.Length..^4]);
            }
            else if (name.StartsWith(ModelItemPrefix, StringComparison.OrdinalIgnoreCase) &&
                     name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                itemModels.Add(name[ModelItemPrefix.Length..^5]);
            }
            else if (name.StartsWith(ModelBlockPrefix, StringComparison.OrdinalIgnoreCase) &&
                     name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                blockModels.Add(name[ModelBlockPrefix.Length..^5]);
            }
            else if (name.StartsWith(LangPrefix, StringComparison.OrdinalIgnoreCase) &&
                     name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                string code = name[LangPrefix.Length..^5];
                if (code.Length > 0 && !code.Contains('/'))
                {
                    languages.Add(code);
                }
            }
        }

        languages.Sort(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> names = LoadNames(archive, languages);
        List<VanillaAssetEntry> entries = BuildEntries(itemModels, itemTextures, blockModels, blockTextures, names);
        return new VanillaCatalog(
            full,
            entries,
            languages,
            itemTextures.Count,
            itemModels.Count,
            blockTextures.Count,
            blockModels.Count);
    }

    private static ZipArchive OpenArchive(FileStream stream, string jarPath)
    {
        try
        {
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }
        catch (InvalidDataException e)
        {
            stream.Dispose();
            throw new InvalidOperationException("这个文件不是有效的 jar/zip：" + jarPath, e);
        }
    }

    public IReadOnlyList<VanillaAssetEntry> Search(
        string? query,
        bool includeItems = true,
        bool includeBlocks = true,
        int limit = 300)
    {
        IEnumerable<VanillaAssetEntry> source = _entries;
        if (!includeItems)
        {
            source = source.Where(entry => !entry.IsItem);
        }

        if (!includeBlocks)
        {
            source = source.Where(entry => entry.IsItem);
        }

        string term = (query ?? string.Empty).Trim();
        if (term.Length > 0)
        {
            source = source.Where(entry =>
                entry.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        int maximum = Math.Max(0, limit);
        return source
            .OrderBy(entry => MatchRank(entry, term))
            .ThenBy(entry => entry.IsItem ? 0 : 1)
            .ThenBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .Take(maximum)
            .ToList();
    }

    /// <summary>关闭缓慢句柄；丢弃目录时请调用。之后再次读取会自动重新打开。</summary>
    public void Dispose()
    {
        lock (_archiveLock)
        {
            _jarArchive?.Dispose();
            _jarArchive = null;
            _jarStream = null;
        }
    }

    private ZipArchive EnsureArchiveLocked()
    {
        if (_jarArchive is not null)
        {
            return _jarArchive;
        }

        if (!File.Exists(JarPath))
        {
            throw new InvalidOperationException("客户端 jar 已被移动或删除：" + JarPath);
        }

        _jarStream = new FileStream(JarPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        _jarArchive = new ZipArchive(_jarStream, ZipArchiveMode.Read, leaveOpen: false);
        return _jarArchive;
    }

    public byte[] ReadAsset(string archivePath)
    {
        string cleaned = ResourcePackMake.CleanArchivePath(archivePath);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cleaned, out byte[]? cached))
            {
                return cached;
            }
        }

        byte[] data;
        lock (_archiveLock)
        {
            ZipArchive archive = EnsureArchiveLocked();
            ZipArchiveEntry entry = archive.GetEntry(cleaned)
                ?? throw new InvalidOperationException("原版 jar 里没有这个文件：" + cleaned);
            long limit = cleaned.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                ? ResourcePackMake.MaximumPngBytes
                : ResourcePackMake.MaximumTextBytes;
            if (entry.Length > limit)
            {
                throw new InvalidOperationException($"{cleaned} 超过单文件上限（{limit >> 20} MB）。");
            }

            data = ReadEntryBytes(entry, limit);
        }
        lock (_cacheLock)
        {
            if (_cache.Count >= CacheLimit)
            {
                _cache.Clear();
            }

            _cache[cleaned] = data;
        }

        return data;
    }

    public bool TryReadAsset(string archivePath, out byte[] data)
    {
        try
        {
            data = ReadAsset(archivePath);
            return true;
        }
        catch (Exception)
        {
            data = [];
            return false;
        }
    }

    public string ReadAssetText(string archivePath)
    {
        byte[] data = ReadAsset(archivePath);
        return Encoding.UTF8.GetString(data);
    }

    public ResourcePackImage ReadImage(string archivePath) => ResourcePackPng.Decode(ReadAsset(archivePath));

    public VanillaExtractResult ExtractEntry(
        ResourcePackProject project,
        VanillaAssetEntry entry,
        bool includeTexture,
        bool includeModel,
        bool includeReferencedTextures = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(entry);
        VanillaExtractResult result = new();
        int budget = 64;
        HashSet<string> addedTextures = new(StringComparer.OrdinalIgnoreCase);
        if (includeTexture && entry.HasTexture)
        {
            AddTexture(project, entry.TexturePath, result, ref budget, addedTextures, cancellationToken, false);
        }

        if (includeModel && entry.HasModel)
        {
            AddModel(project, entry.ModelPath, result, ref budget, addedTextures, includeReferencedTextures, cancellationToken);
        }

        return result;
    }

    public VanillaExtractResult ExtractByCategories(
        ResourcePackProject project,
        VanillaAssetKind categories,
        int maxFiles = 2000,
        bool includeReferencedTextures = true,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        VanillaExtractResult result = new();
        int budget = Math.Clamp(maxFiles, 0, ResourcePackMake.MaximumFiles);
        HashSet<string> writtenTextures = new(StringComparer.OrdinalIgnoreCase);

        if ((categories & VanillaAssetKind.Language) != 0)
        {
            foreach (string code in new[] { "zh_cn", "en_us" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!HasLanguage(code))
                {
                    continue;
                }

                string path = LangPrefix + code + ".json";
                if (!EnsureBudget(project, path, result, ref budget))
                {
                    break;
                }

                try
                {
                    string text = ReadAssetText(path);
                    ResourcePackMake.AddTextFile(project, path, text);
                    result.Added++;
                    result.LanguageFiles++;
                    budget--;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException)
                {
                    result.Skipped++;
                    result.Warnings.Add(path + "：" + e.Message);
                }
            }
        }

        foreach (VanillaAssetEntry entry in _entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget <= 0)
            {
                result.Truncated = true;
                break;
            }

            bool isItem = entry.IsItem;
            bool wantTexture = isItem
                ? (categories & VanillaAssetKind.ItemTexture) != 0
                : (categories & VanillaAssetKind.BlockTexture) != 0;
            bool wantModel = isItem
                ? (categories & VanillaAssetKind.ItemModel) != 0
                : (categories & VanillaAssetKind.BlockModel) != 0;

            if (wantTexture && entry.HasTexture)
            {
                AddTexture(project, entry.TexturePath, result, ref budget, writtenTextures, cancellationToken, false);
                progress?.Report(result.Added);
            }

            if (wantModel && entry.HasModel && budget > 0)
            {
                AddModel(
                    project,
                    entry.ModelPath,
                    result,
                    ref budget,
                    writtenTextures,
                    includeReferencedTextures,
                    cancellationToken);
                progress?.Report(result.Added);
            }

            if (budget <= 0)
            {
                result.Truncated = true;
                break;
            }
        }

        return result;
    }

    public static IReadOnlyList<VanillaVersionJar> FindVersionJars(string? gameDirectory)
    {
        List<VanillaVersionJar> result = [];
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return result;
        }

        string versions = Path.Combine(gameDirectory, "versions");
        if (!Directory.Exists(versions))
        {
            return result;
        }

        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(versions);
        }
        catch (Exception)
        {
            return result;
        }

        foreach (string directory in directories)
        {
            string id = Path.GetFileName(directory);
            if (id.Length == 0)
            {
                continue;
            }

            try
            {
                string inherited = ReadInheritsFrom(Path.Combine(directory, id + ".json"));
                string jarPath = ResolveJarPath(versions, id, inherited, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (jarPath.Length == 0)
                {
                    continue;
                }

                FileInfo info = new(jarPath);
                result.Add(new VanillaVersionJar
                {
                    Id = id,
                    Name = id,
                    JarPath = jarPath,
                    Size = info.Length,
                    InheritedFrom = inherited,
                });
            }
            catch (Exception)
            {
                // 单个版本目录异常不影响其他版本
            }
        }

        result.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    // ---------------- 目录构建 ----------------

    private static List<VanillaAssetEntry> BuildEntries(
        HashSet<string> itemModels,
        HashSet<string> itemTextures,
        HashSet<string> blockModels,
        HashSet<string> blockTextures,
        Dictionary<string, string> names)
    {
        List<VanillaAssetEntry> entries = [];
        foreach (string id in itemModels.Union(itemTextures, StringComparer.Ordinal))
        {
            if (id.Length == 0)
            {
                continue;
            }

            entries.Add(new VanillaAssetEntry
            {
                Id = id,
                Kind = "item",
                DisplayName = ResolveDisplayName(names, "item.minecraft." + id, "item.minecraft." + id.Replace('/', '.')),
                TexturePath = itemTextures.Contains(id) ? TextureItemPrefix + id + ".png" : string.Empty,
                ModelPath = itemModels.Contains(id) ? ModelItemPrefix + id + ".json" : string.Empty,
            });
        }

        foreach (string id in blockModels.Union(blockTextures, StringComparer.Ordinal))
        {
            if (id.Length == 0)
            {
                continue;
            }

            entries.Add(new VanillaAssetEntry
            {
                Id = id,
                Kind = "block",
                DisplayName = ResolveDisplayName(names, "block.minecraft." + id, "block.minecraft." + id.Replace('/', '.')),
                TexturePath = blockTextures.Contains(id) ? TextureBlockPrefix + id + ".png" : string.Empty,
                ModelPath = blockModels.Contains(id) ? ModelBlockPrefix + id + ".json" : string.Empty,
            });
        }

        entries.Sort((left, right) =>
        {
            int kind = string.CompareOrdinal(left.Kind, right.Kind);
            return kind != 0 ? kind : string.Compare(left.Id, right.Id, StringComparison.OrdinalIgnoreCase);
        });
        return entries;
    }

    private static Dictionary<string, string> LoadNames(ZipArchive archive, List<string> languages)
    {
        Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
        string? code = languages.FirstOrDefault(item => string.Equals(item, "zh_cn", StringComparison.OrdinalIgnoreCase))
                       ?? languages.FirstOrDefault(item => string.Equals(item, "en_us", StringComparison.OrdinalIgnoreCase));
        if (code is null)
        {
            return names;
        }

        ZipArchiveEntry? entry = archive.GetEntry(LangPrefix + code + ".json");
        if (entry is null || entry.Length <= 0 || entry.Length > ResourcePackMake.MaximumTextBytes)
        {
            return names;
        }

        try
        {
            using Stream stream = entry.Open();
            using MemoryStream buffer = new();
            stream.CopyTo(buffer);
            using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return names;
            }

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    names[property.Name] = property.Value.GetString() ?? string.Empty;
                }
            }
        }
        catch (Exception)
        {
            // 语言文件损坏时只影响显示名，不影响目录
        }

        return names;
    }

    private static string ResolveDisplayName(Dictionary<string, string> names, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (names.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static int MatchRank(VanillaAssetEntry entry, string term)
    {
        if (term.Length == 0)
        {
            return 3;
        }

        if (string.Equals(entry.Id, term, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (entry.Id.StartsWith(term, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (entry.DisplayName.StartsWith(term, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 3;
    }

    // ---------------- 提取 ----------------

    private static bool EnsureBudget(ResourcePackProject project, string path, VanillaExtractResult result, ref int budget)
    {
        if (budget <= 0)
        {
            result.Truncated = true;
            return false;
        }

        if (ResourcePackMake.GetFile(project, path) is null && project.Files.Count >= ResourcePackMake.MaximumFiles)
        {
            result.Truncated = true;
            budget = 0;
            return false;
        }

        return true;
    }

    private void AddTexture(
        ResourcePackProject project,
        string archivePath,
        VanillaExtractResult result,
        ref int budget,
        HashSet<string> writtenTextures,
        CancellationToken cancellationToken,
        bool referenced)
    {
        if (archivePath.Length == 0 || !writtenTextures.Add(archivePath))
        {
            return;
        }

        if (!EnsureBudget(project, archivePath, result, ref budget))
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] png = ReadAsset(archivePath);
            if (png.Length < ResourcePackMake.PngMagic.Length ||
                !png.AsSpan(0, ResourcePackMake.PngMagic.Length).SequenceEqual(ResourcePackMake.PngMagic))
            {
                result.Skipped++;
                result.Warnings.Add(archivePath + "：不是有效的 PNG 贴图");
                return;
            }

            ResourcePackMake.AddTexture(project, archivePath, png);
            result.Added++;
            result.Textures++;
            budget--;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            if (!referenced)
            {
                result.Skipped++;
                result.Warnings.Add(archivePath + "：" + e.Message);
            }
        }
    }

    private void AddModel(
        ResourcePackProject project,
        string archivePath,
        VanillaExtractResult result,
        ref int budget,
        HashSet<string> writtenTextures,
        bool includeReferencedTextures,
        CancellationToken cancellationToken)
    {
        if (archivePath.Length == 0)
        {
            return;
        }

        if (!EnsureBudget(project, archivePath, result, ref budget))
        {
            return;
        }

        string text;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            text = ReadAssetText(archivePath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            result.Skipped++;
            result.Warnings.Add(archivePath + "：" + e.Message);
            return;
        }

        try
        {
            ResourcePackMake.AddModelJson(project, archivePath, text);
            result.Added++;
            result.Models++;
            budget--;
        }
        catch (InvalidOperationException e)
        {
            result.Skipped++;
            result.Warnings.Add(archivePath + "：" + e.Message);
            return;
        }

        if (!includeReferencedTextures)
        {
            return;
        }

        foreach (string reference in CollectTextureReferences(text))
        {
            if (budget <= 0)
            {
                result.Truncated = true;
                break;
            }

            AddTexture(project, reference, result, ref budget, writtenTextures, cancellationToken, true);
        }
    }

    private static IEnumerable<string> CollectTextureReferences(string modelJson)
    {
        List<string> result = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(modelJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("textures", out JsonElement textures) ||
                textures.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty property in textures.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string value = (property.Value.GetString() ?? string.Empty).Trim();
                if (value.Length == 0 || value.StartsWith('#'))
                {
                    continue;
                }

                try
                {
                    result.Add(ResolveTextureReference(value));
                }
                catch (InvalidOperationException)
                {
                    // 非法的贴图引用直接跳过
                }
            }
        }
        catch (JsonException)
        {
            // 模型不是合法 JSON 时只复制模型本身
        }

        return result;
    }

    private static string ResolveTextureReference(string reference)
    {
        string value = reference.Replace('\\', '/').Trim();
        string namespaceName = "minecraft";
        int colon = value.IndexOf(':');
        if (colon >= 0)
        {
            namespaceName = value[..colon];
            value = value[(colon + 1)..];
        }

        if (namespaceName.Length == 0)
        {
            namespaceName = "minecraft";
        }

        if (value.StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
        {
            value = value["textures/".Length..];
        }

        if (value.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^4];
        }

        return ResourcePackMake.CleanArchivePath($"assets/{namespaceName}/textures/{value}.png");
    }

    // ---------------- 版本 jar 定位 ----------------

    private static string ResolveJarPath(
        string versions,
        string id,
        string inherited,
        int depth,
        HashSet<string> visited)
    {
        if (depth > 8 || !visited.Add(id))
        {
            return string.Empty;
        }

        string directory = Path.Combine(versions, id);
        string direct = Path.Combine(directory, id + ".jar");
        if (File.Exists(direct))
        {
            return direct;
        }

        if (inherited.Length > 0)
        {
            string inheritedJson = Path.Combine(versions, inherited, inherited + ".json");
            string parentJar = ResolveJarPath(
                versions,
                inherited,
                ReadInheritsFrom(inheritedJson),
                depth + 1,
                visited);
            if (parentJar.Length > 0)
            {
                return parentJar;
            }
        }

        try
        {
            if (Directory.Exists(directory))
            {
                string[] jars = Directory.GetFiles(directory, "*.jar");
                if (jars.Length > 0)
                {
                    return jars[0];
                }
            }
        }
        catch (Exception)
        {
        }

        return string.Empty;
    }

    private static string ReadInheritsFrom(string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath))
            {
                return string.Empty;
            }

            FileInfo info = new(jsonPath);
            if (info.Length > 8L << 20)
            {
                return string.Empty;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(jsonPath));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("inheritsFrom", out JsonElement value) &&
                value.ValueKind == JsonValueKind.String)
            {
                return (value.GetString() ?? string.Empty).Trim();
            }
        }
        catch (Exception)
        {
        }

        return string.Empty;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry, long limit)
    {
        using Stream stream = entry.Open();
        using MemoryStream buffer = new();
        byte[] chunk = new byte[81920];
        long total = 0;
        while (true)
        {
            int read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > limit)
            {
                throw new InvalidOperationException("解压数据超过上限，疑似 Zip 炸弹。");
            }

            buffer.Write(chunk, 0, read);
        }

        if (total != entry.Length)
        {
            throw new InvalidOperationException("解压长度与声明不一致。");
        }

        return buffer.ToArray();
    }
}
