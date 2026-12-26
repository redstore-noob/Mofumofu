using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Worlds;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Worlds;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 世界详情 / 编辑弹窗：显示 level.dat 里的真实元数据，并允许修改世界名称、难度、极限模式、
/// 作弊开关与玩家游戏模式；只写回被改动的字段。保存经 <see cref="WorldManagement.SaveEdits"/>：
/// 持锁期间原子写回并在覆盖前生成 <c>*_old</c> 备份；存档被运行中的游戏占用时拒绝写入并在弹窗内提示，
/// 损坏的存档则显示无法读取的原因而不提供编辑控件。
/// </summary>
public sealed class WorldDetailsDialog
{
    private readonly Action<WorldSaveResult>? _onSaved;
    private WorldMetadata? _metadata;
    private string _originalName = string.Empty;
    private int _originalDifficulty = -1;
    private bool _originalHardcore;
    private bool _originalCheats;
    private int _originalGameMode = -1;

    private WorldDetailsDialog(string worldDirectory, Action<WorldSaveResult>? onSaved)
    {
        WorldDirectory = worldDirectory;
        _onSaved = onSaved;
        Panel = MofuDialog.Stack(width: 370, spacing: 12);
    }

    public string WorldDirectory { get; }

    /// <summary>弹窗内容（交给 <see cref="Shell.Dialog"/> 或测试宿主直接承载）。</summary>
    public StackPanel Panel { get; }

    public bool Loaded => _metadata is not null;

    /// <summary>加载失败时的原因；成功时为 null。</summary>
    public string? LoadError { get; private set; }

    // 以下控件在损坏存档（加载失败）时为 null；正常存档时可供测试直接驱动。
    public TextBox? NameBox { get; private set; }

    public ComboBox? DifficultyBox { get; private set; }

    public CheckBox? HardcoreBox { get; private set; }

    public CheckBox? CheatsBox { get; private set; }

    public ComboBox? GameModeBox { get; private set; }

    public Button? SaveButton { get; private set; }

    public Button? CloseButton { get; private set; }

    public TextBlock StatusText { get; private set; } = null!;

    /// <summary>读取存档元数据并构建弹窗内容；不抛异常，读取失败会变成带原因说明的只读提示。</summary>
    public static WorldDetailsDialog Create(string worldDirectory, Action<WorldSaveResult>? onSaved = null)
    {
        var dialog = new WorldDetailsDialog(worldDirectory, onSaved);
        dialog.Build();
        return dialog;
    }

    private void Build()
    {
        StatusText = new TextBlock
        {
            FontSize = 11.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            IsVisible = false,
        };

        try
        {
            _metadata = WorldMetadata.Load(WorldDirectory);
            LoadError = null;
        }
        catch (Exception e) when (e is WorldMetadataException or IOException or UnauthorizedAccessException)
        {
            _metadata = null;
            LoadError = e.Message;
        }

        if (_metadata is null)
        {
            BuildBroken();
            return;
        }

        BuildEditable(_metadata);
    }

    private void BuildBroken()
    {
        Panel.Children.Add(MofuDialog.Notice(L.T("Instances.Worlds.Details.LoadFailed",
            "无法读取存档元数据：{0}", LoadError ?? string.Empty)));
        Panel.Children.Add(MofuDialog.Message(L.T("Instances.Worlds.Details.BrokenHint",
            "存档仍会留在列表里。可以打开存档文件夹手动检查 level.dat / special_level.dat，修复后重新扫描。")));
        Button close = MofuDialog.Cancel(L.T("Common.Close", "关闭"), () => MofuDialog.Close(Panel));
        CloseButton = close;
        Panel.Children.Add(MofuDialog.Footer(close));
    }

    private void BuildEditable(WorldMetadata metadata)
    {
        string unavailable = L.T("Instances.Worlds.Details.FieldUnavailable", "该存档不含此字段，无法修改");

        // 只读信息：文件夹、版本、最后游玩时间与路径。
        var info = new StackPanel { Spacing = 3 };
        void AddInfo(string text) => info.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        AddInfo(L.T("Instances.Worlds.Details.Folder", "存档文件夹：{0}", metadata.FolderName));
        if (!string.IsNullOrWhiteSpace(metadata.VersionName))
        {
            AddInfo(L.T("Instances.Worlds.Details.Version", "游戏版本：{0}", metadata.VersionName!));
        }

        DateTime? lastPlayed = metadata.LastPlayed?.LocalDateTime;
        if (lastPlayed is not null)
        {
            AddInfo(L.T("Instances.Worlds.Details.LastPlayed", "上次游玩：{0}",
                lastPlayed.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
        }

        AddInfo(L.T("Instances.Worlds.Details.Path", "存档路径：{0}", metadata.DirectoryPath));
        Panel.Children.Add(info);

        // 世界名称（LevelName）。
        _originalName = metadata.LevelName ?? string.Empty;
        NameBox = MofuDialog.Input(metadata.LevelName ?? metadata.DisplayName,
            L.T("Instances.Worlds.Details.NameHint", "世界名称"));
        NameBox.IsEnabled = metadata.CanEditLevelName;
        if (!metadata.CanEditLevelName) ToolTip.SetTip(NameBox, unavailable);
        Panel.Children.Add(MofuDialog.Field(L.T("Instances.Worlds.Details.Name", "世界名称"), NameBox));

        // 难度（和平 / 简单 / 普通 / 困难）。
        string[] difficulties =
        [
            L.T("Instances.Worlds.Difficulty.Peaceful", "和平"),
            L.T("Instances.Worlds.Difficulty.Easy", "简单"),
            L.T("Instances.Worlds.Difficulty.Normal", "普通"),
            L.T("Instances.Worlds.Difficulty.Hard", "困难"),
        ];
        WorldDifficulty? difficulty = metadata.Difficulty;
        _originalDifficulty = metadata.CanEditDifficulty && difficulty is { } currentDifficulty ? (int)currentDifficulty : -1;
        DifficultyBox = new ComboBox
        {
            ItemsSource = difficulties,
            SelectedIndex = _originalDifficulty,
            IsEnabled = metadata.CanEditDifficulty,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (!metadata.CanEditDifficulty) ToolTip.SetTip(DifficultyBox, unavailable);
        Panel.Children.Add(MofuDialog.Field(L.T("Instances.Worlds.Details.Difficulty", "难度"), DifficultyBox));

        // 极限模式 / 允许作弊。
        _originalHardcore = metadata.Hardcore ?? false;
        _originalCheats = metadata.AllowCommands ?? false;
        HardcoreBox = new CheckBox
        {
            Content = L.T("Instances.Worlds.Details.Hardcore", "极限模式"),
            IsChecked = _originalHardcore,
            IsEnabled = metadata.CanEditHardcore,
        };
        if (!metadata.CanEditHardcore) ToolTip.SetTip(HardcoreBox, unavailable);
        CheatsBox = new CheckBox
        {
            Content = L.T("Instances.Worlds.Details.Cheats", "允许作弊（命令）"),
            IsChecked = _originalCheats,
            IsEnabled = metadata.CanEditAllowCommands,
        };
        if (!metadata.CanEditAllowCommands) ToolTip.SetTip(CheatsBox, unavailable);
        Panel.Children.Add(new StackPanel { Spacing = 6, Children = { HardcoreBox, CheatsBox } });

        // 玩家当前游戏模式（有可识别的单人玩家档案时）。
        string[] gameModes =
        [
            L.T("Instances.Worlds.GameMode.Survival", "生存"),
            L.T("Instances.Worlds.GameMode.Creative", "创造"),
            L.T("Instances.Worlds.GameMode.Adventure", "冒险"),
            L.T("Instances.Worlds.GameMode.Spectator", "旁观"),
        ];
        WorldGameMode? gameMode = metadata.Player?.GameMode;
        bool canEditGameMode = metadata.CanEditPlayerGameMode;
        _originalGameMode = gameMode is { } currentGameMode ? (int)currentGameMode : -1;
        GameModeBox = new ComboBox
        {
            ItemsSource = gameModes,
            SelectedIndex = _originalGameMode,
            IsEnabled = canEditGameMode,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (!canEditGameMode)
        {
            ToolTip.SetTip(GameModeBox, metadata.HasPlayerData ? unavailable
                : L.T("Instances.Worlds.Details.NoPlayer", "该存档没有可识别的单人玩家数据（例如多人世界）"));
        }

        Panel.Children.Add(MofuDialog.Field(L.T("Instances.Worlds.Details.PlayerGameMode", "玩家游戏模式"), GameModeBox));

        Panel.Children.Add(MofuDialog.Message(L.T("Instances.Worlds.Details.BackupNote",
            "只写回被改动的字段；覆盖前会把原文件自动备份为 *_old。")));
        Panel.Children.Add(StatusText);

        Button close = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(Panel));
        Button save = MofuDialog.Primary(L.T("Instances.Worlds.Details.Save", "保存修改"), () => Save());
        CloseButton = close;
        SaveButton = save;
        Panel.Children.Add(MofuDialog.Footer(close, save));
    }

    /// <summary>
    /// 应用并保存弹窗里的修改。成功（确有字段被写回）返回 true 并回调 <c>onSaved</c>；
    /// 没有修改、名称为空、存档被占用或写入失败返回 false，原因写入 <see cref="StatusText"/>。
    /// </summary>
    public bool Save()
    {
        if (_metadata is null)
        {
            SetStatus(LoadError ?? L.T("Instances.Worlds.Details.LoadFailed", "无法读取存档元数据：{0}", string.Empty), error: true);
            return false;
        }

        string directory = _metadata.DirectoryPath;
        string? newName = null;
        if (NameBox is { IsEnabled: true })
        {
            newName = (NameBox.Text ?? string.Empty).Trim();
            if (newName.Length == 0)
            {
                SetStatus(L.T("Instances.Worlds.Details.NameRequired", "世界名称不能为空。"), error: true);
                return false;
            }
        }

        // 与初始 LevelName 比较前同样去掉首尾空白：名称没被改动时，不会因为原标签带空白而顺手写回。
        string originalName = _originalName.Trim();
        WorldSaveResult result;
        try
        {
            result = WorldManagement.SaveEdits(directory, fresh =>
            {
                if (newName is not null && !string.Equals(newName, originalName, StringComparison.Ordinal))
                {
                    fresh.SetLevelName(newName);
                }

                if (DifficultyBox is { IsEnabled: true } && DifficultyBox.SelectedIndex >= 0
                    && DifficultyBox.SelectedIndex != _originalDifficulty)
                {
                    fresh.SetDifficulty((WorldDifficulty)DifficultyBox.SelectedIndex);
                }

                if (HardcoreBox is { IsEnabled: true } && (HardcoreBox.IsChecked == true) != _originalHardcore)
                {
                    fresh.SetHardcore(HardcoreBox.IsChecked == true);
                }

                if (CheatsBox is { IsEnabled: true } && (CheatsBox.IsChecked == true) != _originalCheats)
                {
                    fresh.SetAllowCommands(CheatsBox.IsChecked == true);
                }

                if (GameModeBox is { IsEnabled: true } && GameModeBox.SelectedIndex >= 0
                    && GameModeBox.SelectedIndex != _originalGameMode)
                {
                    fresh.SetPlayerGameMode((WorldGameMode)GameModeBox.SelectedIndex);
                }
            });
        }
        catch (WorldLockedException)
        {
            SetStatus(L.T("Instances.Worlds.LockedWarning",
                "存档「{0}」正被运行中的游戏占用，请先退出游戏后再操作。", _metadata.DisplayName), error: true);
            return false;
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Instances.Worlds.Details.SaveFailed", "保存失败：{0}", ex.Message), error: true);
            return false;
        }

        if (!result.Changed)
        {
            SetStatus(L.T("Instances.Worlds.Details.NoChanges", "没有需要保存的修改。"), error: false);
            return false;
        }

        RefreshAfterSave();
        SetStatus(L.T("Instances.Worlds.Details.SavedState", "已保存，原文件已备份为 *_old。"), error: false);
        MofuDialog.Close(Panel);
        // 写盘已经成功：之后的宿主回调异常不应被误报成“保存失败”。
        _onSaved?.Invoke(result);
        return true;
    }

    private void RefreshAfterSave()
    {
        try
        {
            WorldMetadata reloaded = WorldMetadata.Load(WorldDirectory);
            _metadata = reloaded;
            _originalName = reloaded.LevelName ?? string.Empty;
            _originalDifficulty = reloaded.Difficulty is { } difficulty ? (int)difficulty : -1;
            _originalHardcore = reloaded.Hardcore ?? false;
            _originalCheats = reloaded.AllowCommands ?? false;
            _originalGameMode = reloaded.Player?.GameMode is { } gameMode ? (int)gameMode : -1;
            if (NameBox is not null) NameBox.Text = reloaded.LevelName ?? reloaded.DisplayName;
        }
        catch (Exception e) when (e is WorldMetadataException or IOException or UnauthorizedAccessException)
        {
            // 保存已经成功；仅用于“弹窗未关闭时再次保存”的基线刷新，重读失败不影响结果。
        }
    }

    private void SetStatus(string text, bool error)
    {
        StatusText.Text = text;
        StatusText.Foreground = ThemeTokens.Brush(error ? "NekoDangerBrush" : "NekoMutedBrush");
        StatusText.IsVisible = !string.IsNullOrEmpty(text);
    }
}
