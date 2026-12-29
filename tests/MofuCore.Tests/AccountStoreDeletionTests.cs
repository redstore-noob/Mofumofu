using System;
using System.IO;
using System.Linq;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 账号删除彻底性回归：删掉的账号不能被异步令牌刷新「复活」。
///
/// 背景：令牌保活 / 启动刷新是异步的，拿到旧快照后若用 Save 写回，
/// 会把用户刚删掉的账号重新插回凭据库。Update* 方法必须只更新仍存在的条目。
/// </summary>
public sealed class AccountStoreDeletionTests : IDisposable
{
    private readonly string _root;
    private readonly AccountStore _store;

    public AccountStoreDeletionTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new AccountStore(new MinecraftTokenCrypto(_root));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static MicrosoftAccount Premium(string name, string uuid) => new()
    {
        Username = name,
        Uuid = uuid,
        AccessToken = "access-old",
        RefreshToken = "refresh-old",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
    };

    private static AuthlibCredential SkinSite(string name, string uuid) => new()
    {
        Username = name,
        ProfileName = name,
        ProfileUuid = uuid,
        ApiRoot = "https://skin.example.com/api/yggdrasil",
        AccessToken = "authlib-old",
    };

    [Fact]
    public void UpdateMicrosoftAccount_after_removal_does_not_resurrect()
    {
        var account = Premium("Steve", Guid.NewGuid().ToString("D"));
        _store.SaveMicrosoftAccount(account);
        Assert.True(_store.RemoveMicrosoftAccount(account.Uuid));

        // 模拟异步刷新：拿着删除前的旧快照，刷新完成后写回
        var refreshed = account.Clone();
        refreshed.AccessToken = "access-new";
        refreshed.RefreshToken = "refresh-new";

        Assert.False(_store.UpdateMicrosoftAccount(refreshed));
        Assert.Empty(_store.LoadMicrosoftAccounts());
    }

    [Fact]
    public void UpdateMicrosoftAccount_updates_existing_without_moving_position()
    {
        var first = Premium("First", Guid.NewGuid().ToString("D"));
        var second = Premium("Second", Guid.NewGuid().ToString("D"));
        _store.SaveMicrosoftAccount(first);
        _store.SaveMicrosoftAccount(second);

        var refreshed = first.Clone();
        refreshed.AccessToken = "access-new";
        Assert.True(_store.UpdateMicrosoftAccount(refreshed));

        var loaded = _store.LoadMicrosoftAccounts();
        Assert.Equal(2, loaded.Count);
        Assert.Equal("Second", loaded[0].Username); // 顺序不变，不像 Save 那样插到最前
        Assert.Equal("access-new", loaded[1].AccessToken);
    }

    [Fact]
    public void UpdateAuthlibAccessToken_after_removal_does_not_resurrect()
    {
        var credential = SkinSite("Alex", Guid.NewGuid().ToString("D"));
        _store.SaveAuthlibCredential(credential);
        Assert.True(_store.RemoveAuthlibCredential(credential.ProfileUuid, credential.ApiRoot));

        // 模拟保活任务在删除后才完成刷新
        Assert.False(_store.UpdateAuthlibAccessToken(
            credential.ProfileUuid, credential.ApiRoot, "authlib-new"));
        Assert.Empty(_store.LoadAuthlibCredentials());
    }

    [Fact]
    public void UpdateAuthlibAccessToken_updates_existing_credential()
    {
        var credential = SkinSite("Alex", Guid.NewGuid().ToString("D"));
        _store.SaveAuthlibCredential(credential);

        Assert.True(_store.UpdateAuthlibAccessToken(
            credential.ProfileUuid, credential.ApiRoot + "/", "authlib-new"));

        var loaded = Assert.Single(_store.LoadAuthlibCredentials());
        Assert.Equal("authlib-new", loaded.AccessToken);
        Assert.Equal(credential.ProfileUuid, loaded.ProfileUuid);
    }

    [Fact]
    public void RemoveOfflineAccount_leaves_nothing_behind()
    {
        _store.SaveOfflineAccount("Notch");
        _store.SaveOfflineAccount("Herobrine");

        Assert.True(_store.RemoveOfflineAccount("notch")); // 大小写不敏感

        var remaining = _store.LoadOfflineAccounts();
        Assert.Equal(new[] { "Herobrine" }, remaining.ToArray());
        Assert.False(_store.RemoveOfflineAccount("notch")); // 再删一次返回 false
    }

    [Fact]
    public void Removal_survives_reload_from_disk()
    {
        var premium = Premium("Steve", Guid.NewGuid().ToString("D"));
        var authlib = SkinSite("Alex", Guid.NewGuid().ToString("D"));
        _store.SaveMicrosoftAccount(premium);
        _store.SaveAuthlibCredential(authlib);
        _store.SaveOfflineAccount("Notch");

        _store.RemoveMicrosoftAccount(premium.Uuid);
        _store.RemoveAuthlibCredential(authlib.ProfileUuid, authlib.ApiRoot);
        _store.RemoveOfflineAccount("Notch");

        // 换一个全新实例从磁盘重读：三个库都必须为空
        MinecraftTokenCrypto.ResetKeyCacheForTests();
        var reopened = new AccountStore(new MinecraftTokenCrypto(_root));
        Assert.Empty(reopened.LoadMicrosoftAccounts());
        Assert.Empty(reopened.LoadAuthlibCredentials());
        Assert.Empty(reopened.LoadOfflineAccounts());
    }
}