using System.Text;

namespace MofuCore.Worlds;

/// <summary>
/// 跨存档 / 服务器 / 数据包共用的文件名校验：
/// 拒绝 Windows 会静默改写（结尾点或空格、保留设备名、非法字符）以及跨平台不安全的路径段，
/// 避免 ZIP 别名条目互相覆盖或生成在其它系统上无法打开的文件。
/// </summary>
internal static class SafeNames
{
    private const string WindowsInvalidChars = "<>:\"/\\|?*";

    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>单个文件 / 文件夹名是否是 Windows 保留设备名（忽略大小写与扩展名，例如 CON、nul.txt、COM1）。</summary>
    public static bool IsReservedDeviceName(string? segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return false;
        }

        string stem = segment;
        int dot = stem.IndexOf('.');
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        stem = stem.TrimEnd(' ');
        foreach (string reserved in ReservedDeviceNames)
        {
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>校验单个路径段；合法返回 null，否则返回可读的中文原因。</summary>
    public static string? GetSegmentProblem(string? segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return "路径段为空";
        }

        if (segment is "." or "..")
        {
            return "路径段不能是 . 或 ..";
        }

        if (segment.EndsWith('.') || segment.EndsWith(' '))
        {
            return "路径段不能以点或空格结尾";
        }

        foreach (char character in segment)
        {
            if (character < 0x20 || character == 0x7F)
            {
                return "路径段包含控制字符";
            }

            if (WindowsInvalidChars.IndexOf(character) >= 0)
            {
                return "路径段包含非法字符";
            }

            if (Array.IndexOf(Path.GetInvalidFileNameChars(), character) >= 0)
            {
                return "路径段包含非法字符";
            }
        }

        if (IsReservedDeviceName(segment))
        {
            return "路径段是系统保留设备名";
        }

        return null;
    }

    public static bool IsValidSegment(string? segment) => GetSegmentProblem(segment) is null;

    /// <summary>把用户提供的名字清理成单个安全路径段（替换非法字符、去掉结尾点/空格、转义保留设备名）。</summary>
    public static string ToSafeSegment(string? name, string fallback)
    {
        StringBuilder builder = new();
        foreach (char character in (name ?? string.Empty).Trim())
        {
            bool bad = character < 0x20 || character == 0x7F ||
                       WindowsInvalidChars.IndexOf(character) >= 0 ||
                       Array.IndexOf(Path.GetInvalidFileNameChars(), character) >= 0;
            builder.Append(bad ? '_' : character);
        }

        string result = builder.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0 || result is "." or "..")
        {
            return fallback;
        }

        return IsReservedDeviceName(result) ? "_" + result : result;
    }
}
