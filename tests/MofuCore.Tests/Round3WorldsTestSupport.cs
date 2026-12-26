using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MofuCore.Nbt;

namespace MofuCore.Tests;

/// <summary>Round3 worlds/server 测试共用夹具：最小 PNG、最小 level.dat、ZIP 构造、目录联接。</summary>
internal static class Round3TestSupport
{
    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>构造带合法 IHDR 与 CRC 的最小 PNG 头（33 字节）。</summary>
    public static byte[] MinimalPng(int width, int height, bool corruptCrc = false)
    {
        byte[] data = new byte[33];
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 13);
        data[12] = (byte)'I';
        data[13] = (byte)'H';
        data[14] = (byte)'D';
        data[15] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20, 4), (uint)height);
        data[24] = 8;
        data[25] = 6;
        uint crc = Crc32(data.AsSpan(12, 17));
        if (corruptCrc)
        {
            crc ^= 0x12345678u;
        }

        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(29, 4), crc);
        return data;
    }

    public static byte[] LevelDat(string name, long lastPlayed = 1_700_000_000_000L, bool includeLastPlayed = true)
    {
        NbtCompound data = new();
        data.SetString("LevelName", name);
        if (includeLastPlayed)
        {
            data.SetLong("LastPlayed", lastPlayed);
        }

        NbtCompound root = new();
        root.SetCompound("Data", data);
        return NbtCodec.Serialize(new NbtFile(root), gzip: true);
    }

    public static string CreateWorld(string savesRoot, string name, long lastPlayed = 1_700_000_000_000L, bool withIcon = false)
    {
        string directory = Path.Combine(savesRoot, name);
        Directory.CreateDirectory(Path.Combine(directory, "region"));
        Directory.CreateDirectory(Path.Combine(directory, "data"));
        File.WriteAllBytes(Path.Combine(directory, "level.dat"), LevelDat(name, lastPlayed));
        File.WriteAllBytes(Path.Combine(directory, "region", "r.0.0.mca"), [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        File.WriteAllText(Path.Combine(directory, "data", "note.txt"), "hello world");
        if (withIcon)
        {
            File.WriteAllBytes(Path.Combine(directory, "icon.png"), MinimalPng(64, 64));
        }

        return directory;
    }

    public static string CreateZip(string path, params (string Name, byte[] Data)[] entries)
    {
        IEnumerable<(string Name, byte[] Data, int ExternalAttributes)> mapped = entries.Select(entry => (entry.Name, entry.Data, 0));
        return CreateZipWithAttributes(path, mapped);
    }

    public static string CreateZipWithAttributes(string path,
        IEnumerable<(string Name, byte[] Data, int ExternalAttributes)> entries)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using FileStream stream = File.Create(path);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] data, int externalAttributes) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            if (externalAttributes != 0)
            {
                entry.ExternalAttributes = externalAttributes;
            }

            using Stream target = entry.Open();
            target.Write(data, 0, data.Length);
        }

        return path;
    }

    public static string[] ReadEntryNames(string zipPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        return archive.Entries.Select(entry => entry.FullName).ToArray();
    }

    public static bool TryCreateJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ProcessStartInfo info = new()
                {
                    FileName = "cmd.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                info.ArgumentList.Add("/c");
                info.ArgumentList.Add("mklink");
                info.ArgumentList.Add("/J");
                info.ArgumentList.Add(linkPath);
                info.ArgumentList.Add(targetPath);
                using Process? process = Process.Start(info);
                if (process is null)
                {
                    return false;
                }

                process.WaitForExit(10000);
                return process.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 探测当前环境能否在 <paramref name="root"/> 下删除目录（单层）。
    /// 受限 Windows 沙箱的继承 ACL 会拒绝删除工作区内目录（Directory.Delete 抛 Access denied），
    /// 这不是被测代码的问题；依赖目录删除的断言据此跳过并在报告里标注环境受限。
    /// </summary>
    public static bool CanDeleteDirectoriesUnder(string root)
    {
        string probe = Path.Combine(root, ".dir-delete-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(probe);
            Directory.Delete(probe, recursive: false);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>删除目录树（遇到联接点 / 符号链接只删链接本身）。</summary>
    public static void DeleteTree(string path)
    {
        if (File.Exists(path) && !Directory.Exists(path))
        {
            File.Delete(path);
            return;
        }

        if (!Directory.Exists(path))
        {
            return;
        }

        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (Directory.Exists(entry))
            {
                DeleteTree(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }

        Directory.Delete(path, recursive: false);
    }
}
