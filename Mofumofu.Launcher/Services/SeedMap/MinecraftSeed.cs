using System;
using System.Globalization;

namespace Mofumofu.Launcher.Services.SeedMap;

/// <summary>与 Minecraft 一致的种子输入解析：数字按 64 位整数读取，其余文本按 Java 字符串哈希转换。</summary>
public static class MinecraftSeed
{
    public static bool TryParse(string? input, out long seed)
    {
        seed = 0;
        string text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return true;

        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out seed))
        {
            return true;
        }

        // 纯数字但超出 long 范围时不要悄悄按字符串哈希，按无效种子处理。
        bool numeric = true;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (i == 0 && (c == '+' || c == '-')) continue;
            if (c is < '0' or > '9')
            {
                numeric = false;
                break;
            }
        }

        if (numeric)
        {
            seed = 0;
            return false;
        }

        seed = FromText(text);
        return true;
    }

    /// <summary>Java <c>String.hashCode()</c>：按 UTF-16 代码单元 31 进制累加，溢出截断为 32 位。</summary>
    public static long FromText(string text)
    {
        int hash = 0;
        for (int i = 0; i < text.Length; i++)
        {
            hash = unchecked(31 * hash + text[i]);
        }

        return hash;
    }

    public static string Format(long seed) => seed.ToString(CultureInfo.InvariantCulture);
}
