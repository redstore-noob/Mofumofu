using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 皮肤档案缓存与本地文件名安全：体积上限边读边断流、优先按 UUID 拉取档案跳过改名反查、
/// 文件名清洗无碰撞且兼容旧自定义皮肤路径、并发写缓存不共用固定 .tmp。
/// </summary>
public sealed class SkinCacheAndFileSafetyTests : IDisposable
{
    public void Dispose() => MojangProfileService.HttpForTests = null;

    [Fact]
    public async Task ReadBoundedBytes_stops_reading_stream_once_limit_exceeded()
    {
        byte[] big = new byte[4 * 1024 * 1024];
        var counting = new CountingReadStream(new MemoryStream(big));

        byte[]? result = await MojangProfileService.ReadBoundedBytesAsync(counting, 1024, default);

        Assert.Null(result);
        Assert.True(counting.BytesRead <= 64 * 1024,
            $"超过上限后应立即停止读取流，实际已读 {counting.BytesRead} 字节（旧实现先全量读入 4MB 再判超限）");

        byte[] small = new byte[256];
        byte[]? ok = await MojangProfileService.ReadBoundedBytesAsync(new MemoryStream(small), 1024, default);
        Assert.NotNull(ok);
        Assert.Equal(256, ok!.Length);
    }

    [Fact]
    public async Task FetchAsync_with_known_uuid_skips_username_lookup_and_reads_textures()
    {
        const string uuidDashed = "01234567-89ab-cdef-0123-456789abcdef";
        const string uuidCompact = "0123456789abcdef0123456789abcdef";
        byte[] png = File.ReadAllBytes(AssetPath("alex.png"));
        string texturesJson = "{\"textures\":{\"SKIN\":{\"url\":\"https://textures.minecraft.net/texture/skinhash\",\"metadata\":{\"model\":\"slim\"}}}}";
        string profileJson = "{\"id\":\"" + uuidCompact + "\",\"name\":\"NewOfficialName\",\"properties\":[{\"name\":\"textures\",\"value\":\"" +
                             Convert.ToBase64String(Encoding.UTF8.GetBytes(texturesJson)) + "\"}]}";

        var urls = new List<string>();
        MojangProfileService.HttpForTests = new HttpClient(new FakeHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            lock (urls) urls.Add(url);
            if (url == $"https://sessionserver.mojang.com/session/minecraft/profile/{uuidCompact}")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(profileJson, Encoding.UTF8, "application/json") };
            if (url == "https://textures.minecraft.net/texture/skinhash")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        SkinTexture? result = await MojangProfileService.FetchAsync("OldNameBeforeRename", default, uuidDashed);

        Assert.NotNull(result);
        Assert.True(result!.Slim);
        Assert.Equal("NewOfficialName", result.Name);
        Assert.DoesNotContain(urls, u => u.Contains("api.mojang.com/users/profiles", StringComparison.Ordinal));
        Assert.Contains($"https://sessionserver.mojang.com/session/minecraft/profile/{uuidCompact}", urls);
    }

    [Fact]
    public void Account_file_names_do_not_collide_and_legacy_custom_skins_still_load()
    {
        Assert.Equal("Alex", SkinTextureService.SanitizeAccountFileName("Alex"));
        Assert.Equal("_Alex", SkinTextureService.SanitizeAccountFileName("_Alex"));
        Assert.NotEqual(SkinTextureService.SanitizeAccountFileName("_Alex"), SkinTextureService.SanitizeAccountFileName("Alex"));
        Assert.NotEqual(SkinTextureService.SanitizeAccountFileName("CON"), SkinTextureService.SanitizeAccountFileName("CON_"));
        Assert.NotEqual(SkinTextureService.SanitizeAccountFileName("a.b"), SkinTextureService.SanitizeAccountFileName("a:b"));
        Assert.False(SkinTextureService.SanitizeAccountFileName("CON").Split('.')[0].Equals("CON", StringComparison.OrdinalIgnoreCase));

        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "legacy-skin-" + Guid.NewGuid().ToString("N"));
        string oldRoot = SkinTextureService.RootDirectory;
        try
        {
            SkinTextureService.RootDirectory = root;
            // 手工放置旧版清洗规则保存的自定义皮肤（含特殊字符名映射到 a_b.png）：新哈希路径不存在时应回退读到它
            string customDir = Path.Combine(root, "custom");
            Directory.CreateDirectory(customDir);
            string legacyPath = Path.Combine(customDir, SkinTextureService.LegacySanitizeAccountFileName("a.b") + ".png");
            File.WriteAllBytes(legacyPath, [1, 2, 3]);

            Assert.Equal(legacyPath, SkinTextureService.ExistingCustomSkin("a.b"));

            string src = AssetPath("steve.png");
            string newPath = SkinTextureService.SaveCustomSkin(src, "a.b");
            Assert.NotEqual(legacyPath, newPath);
            Assert.Equal(newPath, SkinTextureService.ExistingCustomSkin("a.b"));

            SkinTextureService.DeleteCustomSkin("a.b");
            Assert.False(File.Exists(newPath));
        }
        finally
        {
            SkinTextureService.RootDirectory = oldRoot;
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task Concurrent_WriteCache_never_collides_on_fixed_tmp_or_corrupts_json()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "cache-race-" + Guid.NewGuid().ToString("N"));
        string oldRoot = SkinTextureService.RootDirectory;
        try
        {
            SkinTextureService.RootDirectory = root;
            string textureUrl = "data:image/png;base64," + Convert.ToBase64String([137, 80, 78, 71]);
            var texture = new SkinTexture("CacheUser", textureUrl, null, false, "test");

            await Task.WhenAll(Enumerable.Range(0, 60).Select(_ =>
                Task.Run(() => MojangProfileService.WriteCache("CacheUser", texture))));

            string profilesDir = Path.Combine(root, "profiles");
            Assert.True(Directory.Exists(profilesDir));
            Assert.Empty(Directory.GetFiles(profilesDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(profilesDir, "*", SearchOption.TopDirectoryOnly)
                .Where(p => p.Contains(".tmp", StringComparison.Ordinal)));
            Assert.NotNull(MojangProfileService.ReadCache("CacheUser"));
        }
        finally
        {
            SkinTextureService.RootDirectory = oldRoot;
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static string AssetPath(string fileName)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx")))
                return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
        }
        throw new FileNotFoundException("找不到内置皮肤资源：" + fileName);
    }

    private sealed class CountingReadStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = inner.Read(buffer.Span);
            BytesRead += n;
            return new ValueTask<int>(n);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }
}
