using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Skin3D;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮审计回归：Skin3D 的贴图加载与渲染状态。
/// R4 皮肤 / 披风 / 名牌数据与脏标志必须作为同一份快照原子交接给渲染线程；
/// R5 OpenGL 上下文丢失后要复位失败标志并强制重新上传贴图 / 重建网格；
/// R6 SkinTextureLoader 只允许 http(s) / data:image 且限制来源大小与图片尺寸，不能再读任意本地文件或解压炸弹。
/// </summary>
[Trait("Category", "UI")]
public sealed class Round3SkinTests
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private static string AssetPath(string fileName, [CallerFilePath] string sourceFile = "")
    {
        // 产物写到仓库外（例如 --artifacts-path %TEMP%\...）时 AppContext.BaseDirectory 不在仓库树下，
        // 因此依次从程序目录、当前目录、本测试源文件所在位置向上查找仓库根目录。
        foreach (string? start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory, Path.GetDirectoryName(sourceFile) })
        {
            if (string.IsNullOrEmpty(start)) continue;
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
            {
                if (!File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) continue;
                return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
            }
        }
        throw new FileNotFoundException("找不到仓库根目录或内置皮肤：" + fileName);
    }

    private static byte[] LoadAsset(string fileName) => File.ReadAllBytes(AssetPath(fileName));

    private static T GetField<T>(object target, string name)
    {
        FieldInfo field = target.GetType().GetField(name, PrivateInstance)!;
        Assert.NotNull(field);
        return (T)field.GetValue(target)!;
    }

    private static void SetField(object target, string name, object? value)
    {
        FieldInfo field = target.GetType().GetField(name, PrivateInstance)!;
        Assert.NotNull(field);
        field.SetValue(target, value);
    }

    private static void WriteBe32(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)(value >> 24);
        data[offset + 1] = (byte)(value >> 16);
        data[offset + 2] = (byte)(value >> 8);
        data[offset + 3] = (byte)value;
    }

    private static byte[] FakePng(uint width, uint height)
    {
        byte[] png = new byte[33];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(png, 0);
        WriteBe32(png, 8, 13);
        png[12] = (byte)'I';
        png[13] = (byte)'H';
        png[14] = (byte)'D';
        png[15] = (byte)'R';
        WriteBe32(png, 16, width);
        WriteBe32(png, 20, height);
        png[24] = 8;
        png[25] = 6;
        return png;
    }

    private sealed class SingleResponseServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _serve;

        public SingleResponseServer(byte[] body)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/skin.png";
            _serve = Task.Run(async () =>
            {
                try
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync();
                    using NetworkStream stream = client.GetStream();
                    byte[] buffer = new byte[4096];
                    int total = 0;
                    while (total < buffer.Length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(total));
                        if (read <= 0) break;
                        total += read;
                        string text = Encoding.ASCII.GetString(buffer, 0, total);
                        if (text.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                    }

                    string headers = $"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
                    await stream.WriteAsync(body);
                    await stream.FlushAsync();
                }
                catch
                {
                }
            });
        }

        public string Url { get; }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
            try { _serve.Wait(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // R6 SkinTextureLoader
    // ------------------------------------------------------------------

    private static async Task<byte[]> ReadBytesAsync(string source, CancellationToken cancellationToken = default)
    {
        Type loader = typeof(SkinView3D).Assembly.GetType("Mofumofu.Skin3D.SkinTextureLoader", throwOnError: true)!;
        MethodInfo? read = loader.GetMethod("ReadBytesAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, new[] { typeof(string), typeof(CancellationToken) }, null);
        Assert.NotNull(read);
        try
        {
            return await (Task<byte[]>)read!.Invoke(null, new object?[] { source, cancellationToken })!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    [Fact]
    public async Task Skin_loader_rejects_local_file_paths_and_non_image_data_urls()
    {
        byte[] steve = LoadAsset("steve.png");
        string existing = AssetPath("steve.png");
        Assert.True(File.Exists(existing));

        // 本地路径与 file:// 都不允许读取（不写临时文件，避开受限环境下的目录 ACL 噪声）。
        await Assert.ThrowsAsync<NotSupportedException>(() => ReadBytesAsync(existing));
        await Assert.ThrowsAsync<NotSupportedException>(() => ReadBytesAsync(new Uri(existing).AbsoluteUri));

        // data: 只接受 image/*；旧实现不看媒体类型，text/plain 里塞 PNG 也会被解码并加载。
        string plain = "data:text/plain;base64," + Convert.ToBase64String(steve);
        await Assert.ThrowsAsync<NotSupportedException>(() => ReadBytesAsync(plain));

        byte[] ok = await ReadBytesAsync("data:image/png;base64," + Convert.ToBase64String(steve));
        Assert.Equal(steve, ok);
    }

    [Fact]
    public async Task Skin_loader_enforces_source_size_limit_for_data_url_and_http()
    {
        byte[] steve = LoadAsset("steve.png");
        byte[] padded = new byte[steve.Length + 3 * 1024 * 1024];
        steve.CopyTo(padded, 0);
        string hugeDataUrl = "data:image/png;base64," + Convert.ToBase64String(padded);

        Exception? dataError = await Record.ExceptionAsync(() => ReadBytesAsync(hugeDataUrl));
        Assert.NotNull(dataError);
        Assert.Contains("上限", dataError!.Message, StringComparison.Ordinal);

        using var server = new SingleResponseServer(padded);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Exception? httpError = await Record.ExceptionAsync(() => ReadBytesAsync(server.Url, timeout.Token));
        Assert.NotNull(httpError);
        Assert.Contains("上限", httpError!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Skin_loader_accepts_valid_http_and_data_url_sources()
    {
        byte[] steve = LoadAsset("steve.png");
        string dataUrl = "data:image/png;base64," + Convert.ToBase64String(steve);
        Assert.Equal(steve, await ReadBytesAsync(dataUrl));

        using var server = new SingleResponseServer(steve);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] overHttp = await ReadBytesAsync(server.Url, timeout.Token);
        Assert.Equal(steve, overHttp);

        HeadlessUi.Run(() =>
        {
            var viewer = new SkinView3D();
            viewer.LoadSkin(overHttp);
            Assert.True(viewer.HasSkin);
            Assert.Equal(SkinModel.Classic, viewer.ResolvedModel);

            var fromData = new SkinView3D();
            fromData.LoadSkin(Convert.FromBase64String(steve.Length > 0 ? dataUrl[(dataUrl.IndexOf(',') + 1)..] : string.Empty));
            Assert.True(fromData.HasSkin);
        });
    }

    [Fact]
    public void Skin_decoder_rejects_oversized_image_dimensions_before_bitmap_decode()
    {
        HeadlessUi.Run(() =>
        {
            Type loader = typeof(SkinView3D).Assembly.GetType("Mofumofu.Skin3D.SkinTextureLoader", throwOnError: true)!;
            MethodInfo? decodeSkin = loader.GetMethod("DecodeSkin", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null, new[] { typeof(byte[]), typeof(bool).MakeByRefType() }, null);
            Assert.NotNull(decodeSkin);

            object?[] args = { FakePng(5000, 10), false };
            Exception? error = Record.Exception(() => decodeSkin!.Invoke(null, args));
            if (error is TargetInvocationException { InnerException: not null } wrapped) error = wrapped.InnerException;
            Assert.NotNull(error);
            Assert.IsType<InvalidDataException>(error);
            Assert.Contains("尺寸", error!.Message, StringComparison.Ordinal);
        });
    }

    // ------------------------------------------------------------------
    // R5 OpenGL 上下文丢失复位
    // ------------------------------------------------------------------

    [Fact]
    public void OnOpenGlLost_resets_failure_flag_and_forces_texture_and_mesh_reupload()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new SkinView3D();
            MethodInfo? lost = typeof(SkinView3D).GetMethod("OnOpenGlLost", PrivateInstance, null, Type.EmptyTypes, null);
            Assert.NotNull(lost);

            SetField(viewer, "_glFailed", true);
            SetField(viewer, "_skinTextureDirty", false);
            SetField(viewer, "_capeTextureDirty", false);
            SetField(viewer, "_nameTagTextureDirty", false);
            SetField(viewer, "_meshesDirty", false);
            SetField(viewer, "_skinTexture", 11u);
            SetField(viewer, "_capeTexture", 12u);
            SetField(viewer, "_nameTagTexture", 13u);
            SetField(viewer, "_program", 14u);

            try
            {
                lost!.Invoke(viewer, null);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            }

            Assert.False(GetField<bool>(viewer, "_glFailed"));
            Assert.True(GetField<bool>(viewer, "_skinTextureDirty"));
            Assert.True(GetField<bool>(viewer, "_capeTextureDirty"));
            Assert.True(GetField<bool>(viewer, "_nameTagTextureDirty"));
            Assert.True(GetField<bool>(viewer, "_meshesDirty"));
            Assert.Equal(0u, GetField<uint>(viewer, "_skinTexture"));
            Assert.Equal(0u, GetField<uint>(viewer, "_capeTexture"));
            Assert.Equal(0u, GetField<uint>(viewer, "_nameTagTexture"));
            Assert.Equal(0u, GetField<uint>(viewer, "_program"));
            Assert.Null(viewer.GetType().GetField("_gl", PrivateInstance)!.GetValue(viewer));
        });
    }

    // ------------------------------------------------------------------
    // R4 渲染状态快照原子性
    // ------------------------------------------------------------------

    [Fact]
    public void CaptureRenderState_is_atomic_with_concurrent_skin_updates()
    {
        byte[] steve = LoadAsset("steve.png");
        byte[] alex = LoadAsset("alex.png");

        HeadlessUi.Run(() =>
        {
            var viewer = new SkinView3D();
            MethodInfo? capture = typeof(SkinView3D).GetMethod("CaptureRenderState", PrivateInstance, null, Type.EmptyTypes, null);
            Assert.NotNull(capture);

            object? Capture() => capture!.Invoke(viewer, null);
            object? Read(object state, string property) =>
                state.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(state);

            bool done = false;
            Exception? readerError = null;
            int snapshots = 0;
            int changesObserved = 0;
            var reader = Task.Run(() =>
            {
                object? previousData = null;
                try
                {
                    while (Volatile.Read(ref done) == false)
                    {
                        object? state = Capture();
                        if (state is null) throw new InvalidOperationException("CaptureRenderState 返回了 null。");
                        object? data = Read(state, "SkinData");
                        bool dirty = (bool)(Read(state, "SkinDirty") ?? false);
                        if (data is not null)
                        {
                            bool sameReference = ReferenceEquals(data, previousData);
                            if (dirty == sameReference)
                            {
                                throw new InvalidOperationException(
                                    $"快照撕裂：皮肤数据引用{(sameReference ? "未变" : "已变")}但 SkinDirty={dirty}");
                            }
                            if (!sameReference) changesObserved++;
                            previousData = data;
                        }
                        snapshots++;
                        if ((snapshots & 0x3F) == 0) Thread.Yield();
                    }
                }
                catch (Exception error)
                {
                    readerError = error;
                }
            });

            for (int i = 0; i < 300; i++)
            {
                viewer.LoadSkin((i & 1) == 0 ? steve : alex);
            }
            Volatile.Write(ref done, true);
            Assert.True(reader.Wait(TimeSpan.FromSeconds(10)), "渲染状态快照线程没有在限定时间内结束");
            if (readerError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(readerError).Throw();
            }
            Assert.True(snapshots > 0);
            Assert.True(changesObserved > 0);
        });
    }
}
