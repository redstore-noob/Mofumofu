using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MofuCore.Account;
using MofuCore.Config;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>GameState 与 LocalSettings 同步（非 UI 分类，纳入 Linux launcher-logic 硬门禁）。</summary>
[Collection("AgentSettings")]
public sealed class GameStateAccountSelectionTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldRoot;
    private readonly string _oldSelected;

    public GameStateAccountSelectionTests()
    {
        _oldRoot = YamlRead.DataRoot;
        _oldSelected = LocalSettings.Current.SelectedAccountName;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "gs-sel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        GameState.ResetForTests();
        LocalSettings.Current.SelectedAccountName = _oldSelected;
        YamlRead.DataRoot = _oldRoot;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void SetAccount_works_even_after_caller_already_wrote_LocalSettings_and_raises_Changed_once()
    {
        HeadlessUi.Run(() =>
        {
            LocalSettings.Current.SelectedAccountName = "AccountA";
            GameState.ResetForTests();

            int changedCount = 0;
            void Handler() => changedCount++;
            GameState.Changed += Handler;
            try
            {
                // 复刻旧版错误调用顺序：先写 LocalSettings 再调 SetAccount；旧实现里 SetAccount 看到相等直接 return。
                LocalSettings.Current.SelectedAccountName = "AccountB";
                GameState.SetAccount("AccountB");

                Assert.Equal(1, changedCount);
                Assert.Equal("AccountB", GameState.SelectedAccount);
                Assert.True(LocalSettings.Save());
                Assert.True(File.Exists(Path.Combine(YamlRead.ConfigDirectory, "settings.yaml")));

                // 重复设同一个账号不再重复触发 Changed
                GameState.SetAccount("AccountB");
                Assert.Equal(1, changedCount);

                // 未先写 LocalSettings 时，显式 SetAccount 也必须压住内存与 LocalSettings 的旧值分歧
                GameState.SetAccount("AccountC");
                Assert.Equal("AccountC", GameState.SelectedAccount);
                Assert.Equal(2, changedCount);
            }
            finally
            {
                GameState.Changed -= Handler;
            }
        });
    }
}

[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class AccountDeleteAndSkinUploadUiTests
{
    [Fact]
    public void Delete_removes_only_the_specific_row_type_and_failure_leaves_UI_and_selection_untouched()
    {
        HeadlessUi.Run(() =>
        {
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "del-row-" + Guid.NewGuid().ToString("N"));
            string vaultDir = Path.Combine(root, "vault");
            Directory.CreateDirectory(vaultDir);
            string oldDataRoot = YamlRead.DataRoot;
            string oldSelected = LocalSettings.Current.SelectedAccountName;
            var window = new Window { Width = 1280, Height = 900 };

            try
            {
                YamlRead.DataRoot = root;
                MinecraftTokenCrypto.SetDefaultStorageDirectoryForTests(vaultDir);

                var store = new AccountStore(new MinecraftTokenCrypto(vaultDir));
                const string uuidMs = "aaaaaaaa111122223333444444444444";
                const string uuidAuth = "bbbbbbbb111122223333444444444444";
                store.SaveMicrosoftAccount(new MicrosoftAccount { Username = "Shared", Uuid = uuidMs, RefreshToken = "rt-ms", AccessToken = "at-ms" });
                store.SaveAuthlibCredential(new AuthlibCredential
                {
                    ProfileName = "Shared", ProfileUuid = uuidAuth, Username = "mail@example.com",
                    ApiRoot = "https://skin.example.com/api", AccessToken = "auth-at",
                });
                store.SaveOfflineAccount("Shared");

                LocalSettings.Current.SelectedAccountName = "Shared";
                List<AccountRow> LoadFromStore()
                {
                    var list = new List<AccountRow>();
                    foreach (var ms in store.LoadMicrosoftAccounts())
                        list.Add(new AccountRow(ms.Username, true, false) { Uuid = ms.Uuid });
                    foreach (var cr in store.LoadAuthlibCredentials())
                        list.Add(new AccountRow(string.IsNullOrWhiteSpace(cr.ProfileName) ? cr.Username : cr.ProfileName, false, false)
                        {
                            IsAuthlib = true,
                            AuthlibProfileUuid = cr.ProfileUuid,
                            AuthlibApiRoot = cr.ApiRoot,
                        });
                    foreach (var name in store.LoadOfflineAccounts())
                        list.Add(new AccountRow(name, false, false));
                    return list;
                }

                var fake = new StubManagement();
                var view = new AccountView(LoadFromStore, fake);
                window.Content = view;
                window.Show();
                Pump(6);

                FieldInfo accountsField = typeof(AccountView).GetField("_accounts", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var viewAccounts = (System.Collections.IList)accountsField.GetValue(view)!;
                Assert.Equal(3, viewAccounts.Count);

                // 只删皮肤站那一行：正版与同名离线账号必须原样保留
                AccountRow authRow = viewAccounts.Cast<AccountRow>().Single(r => r.IsAuthlib);
                typeof(AccountView).GetMethod("DeleteAccount", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(view, new object[] { authRow });

                Assert.Empty(store.LoadAuthlibCredentials());
                Assert.Single(store.LoadMicrosoftAccounts());
                Assert.Single(store.LoadOfflineAccounts());
                Assert.Equal(2, viewAccounts.Count);

                // 制造凭据库损坏：删除正版行失败时 UI 行与选中名保持不变，文件不被覆写
                string vaultFile = Path.Combine(vaultDir, "accounts.token");
                File.WriteAllText(vaultFile, "mofuenc1:corrupted-data");
                LocalSettings.Current.SelectedAccountName = "Shared";
                AccountRow msRow = viewAccounts.Cast<AccountRow>().Single(r => r.IsMicrosoft);
                typeof(AccountView).GetMethod("DeleteAccount", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(view, new object[] { msRow });

                Assert.Equal(2, viewAccounts.Count);
                Assert.Contains(viewAccounts.Cast<AccountRow>().ToList(), r => r.IsMicrosoft);
                Assert.Equal("Shared", LocalSettings.Current.SelectedAccountName);
                Assert.Equal("mofuenc1:corrupted-data", File.ReadAllText(vaultFile));
            }
            finally
            {
                window.Close();
                Pump(2);
                MinecraftTokenCrypto.SetDefaultStorageDirectoryForTests(null);
                MinecraftTokenCrypto.ResetKeyCacheForTests();
                LocalSettings.Current.SelectedAccountName = oldSelected;
                YamlRead.DataRoot = oldDataRoot;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        });
    }

    [Fact]
    public void Stage_upload_uses_management_service_and_removes_old_local_custom_skin_file()
    {
        HeadlessUi.Run(() =>
        {
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "stage-skin-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string oldDataRoot = YamlRead.DataRoot;
            string oldSelected = LocalSettings.Current.SelectedAccountName;
            string oldSkinRoot = SkinTextureService.RootDirectory;
            var window = new Window { Width = 1280, Height = 900 };
            string rowName = "SkinDel" + Guid.NewGuid().ToString("N")[..8];

            try
            {
                YamlRead.DataRoot = root;
                SkinTextureService.RootDirectory = Path.Combine(root, "skins");
                string sourcePng = RepoAsset("alex.png");
                SkinTextureService.SaveCustomSkin(sourcePng, rowName);
                Assert.NotNull(SkinTextureService.ExistingCustomSkin(rowName));

                LocalSettings.Current.SelectedAccountName = rowName;
                var fake = new StubManagement();
                var rows = new List<AccountRow> { new(rowName, isMicrosoft: true, isDefault: true) { Uuid = Guid.NewGuid().ToString("N"), CustomSkinPath = SkinTextureService.CustomSkinPath(rowName) } };
                var view = new AccountView(() => rows, fake) { SkinFilePicker = () => Task.FromResult<string?>(sourcePng) };
                window.Content = view;
                window.Show();
                Pump(8);

                // 触发主舞台 Dock 的上传入口
                typeof(AccountView).GetMethod("OnUploadSkinClick", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(view, new object?[] { null, new RoutedEventArgs() });

                PumpUntil(() => fake.UploadCount == 1 && SkinTextureService.ExistingCustomSkin(rowName) is null, 8000);

                Assert.Equal(1, fake.UploadCount);
                Assert.Null(SkinTextureService.ExistingCustomSkin(rowName));
                Assert.Null(rows[0].CustomSkinPath);
            }
            finally
            {
                window.Close();
                Pump(2);
                SkinTextureService.DeleteCustomSkin(rowName);
                SkinTextureService.RootDirectory = oldSkinRoot;
                LocalSettings.Current.SelectedAccountName = oldSelected;
                YamlRead.DataRoot = oldDataRoot;
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        });
    }

    private static string RepoAsset(string fileName)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx")))
                return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
        }
        throw new FileNotFoundException("找不到内置皮肤资源：" + fileName);
    }

    private static void Pump(int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(15);
        }
        Assert.True(condition(), "等待异步界面状态超时");
    }

    private sealed class StubManagement : IAccountManagementService
    {
        private int _uploads;
        public int UploadCount => Volatile.Read(ref _uploads);
        public string OptiFineCapeUrl => string.Empty;
        public Task<AccountContentSnapshot> GetContentAsync(AccountRow account, CancellationToken cancellationToken = default)
            => Task.FromResult(AccountContentSnapshot.LocalOnly(account.IsMicrosoft ? ManagedAccountKind.Microsoft : ManagedAccountKind.Offline, account.Name));
        public Task<AccountManagementResult> SetActiveCapeAsync(AccountRow account, AccountCape? cape, CancellationToken cancellationToken = default)
            => Task.FromResult(AccountManagementResult.Ok("ok"));
        public Task<AccountManagementResult> UploadSkinAsync(AccountRow account, byte[] pngBytes, bool slim, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _uploads);
            return Task.FromResult(AccountManagementResult.Ok("已上传"));
        }
        public Task<AccountManagementResult> ChangeUsernameAsync(AccountRow account, string newUsername, CancellationToken cancellationToken = default)
            => Task.FromResult(AccountManagementResult.Ok("ok"));
        public Task<byte[]?> LoadCapeTextureAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);
    }
}
