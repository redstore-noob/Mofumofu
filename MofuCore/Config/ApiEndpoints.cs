namespace MofuCore.Config;

public static class ApiEndpoints
{
    public const string MojangManifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    public const string MojangLauncherMeta = "https://launchermeta.mojang.com";

    public const string MojangLibraries = "https://libraries.minecraft.net";

    public const string FabricMeta = "https://meta.fabricmc.net/v2";

    public const string FabricMaven = "https://maven.fabricmc.net";

    public const string QuiltMeta = "https://meta.quiltmc.org/v3";

    public const string QuiltMaven = "https://maven.quiltmc.org/repository/release";

    public const string ForgeMaven = "https://maven.minecraftforge.net";

    public const string ForgeFiles = "https://files.minecraftforge.net";

    public const string NeoForgeMaven = "https://maven.neoforged.net/releases";

    public const string NeoForgeVersionApi = "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged";
    public const string NeoForgeVersionApiMirror = "https://neoforged.forgecdn.net/api/maven/versions/releases/net/neoforged";

    /// <summary>Legacy Fabric 元数据（profile 与版本列表）。</summary>
    public const string LegacyFabricMeta = "https://meta.legacyfabric.net";

    /// <summary>Legacy Fabric 官方 Maven；其 profile 的 net.legacyfabric:intermediary 指向这里。</summary>
    public const string LegacyFabricMaven = "https://maven.legacyfabric.net";

    public const string BmclApi = "https://bmclapi2.bangbang93.com";

    /// <summary>Maven Central 官方地址；部分加载器 / 第三方库的 version JSON 会直接引用这里。</summary>
    public const string MavenCentral = "https://repo1.maven.org/maven2";

    /// <summary>Maven Central 的 Apache 官方别名；与 repo1.maven.org 指向同一仓库。</summary>
    public const string MavenCentralApache = "https://repo.maven.apache.org/maven2";

    /// <summary>Maven Central 的腾讯云公共镜像（repo1.maven.org / repo.maven.apache.org 的备选）。</summary>
    public const string TencentMavenMirror = "https://mirrors.cloud.tencent.com/nexus/repository/maven-public";

    /// <summary>Maven Central 的阿里云公共镜像。</summary>
    public const string AliyunMavenMirror = "https://maven.aliyun.com/repository/public";

    public const string GitHubApi = "https://api.github.com";

    public const string ModrinthApi = "https://api.modrinth.com/v2";

    public const string OptiFine = "https://optifine.net";

    public const string GitHubReleasesApi = "https://api.github.com";

    public const string GitHubReleasesPage = "https://github.com";
}
