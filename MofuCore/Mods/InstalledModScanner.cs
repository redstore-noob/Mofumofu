using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MofuCore.Mods;

/// <summary>
/// 已安装模组扫描器：只读枚举 mods 目录顶层的 *.jar（以及 jar 内 META-INF/jars、META-INF/jarjar 内嵌 jar），
/// 解析 Fabric / Quilt / Forge / NeoForge / legacy mcmod.info 元数据；*.disabled 文件被忽略并记录在 DisabledFiles。
/// 不执行 jar 内任何代码，不联网，不修改文件；单个坏 jar 只产生警告，不影响其它 jar。
/// </summary>
public static class InstalledModScanner
{
    public static InstalledModScanResult Scan(string modsDirectory, ModScannerLimits? limits = null, CancellationToken cancellationToken = default)
    {
        string directory = (modsDirectory ?? "").Trim();
        limits ??= ModScannerLimits.Default;

        var mods = new List<InstalledMod>();
        var disabled = new List<string>();
        var warnings = new List<ModScanWarning>();

        if (directory.Length == 0)
            return new InstalledModScanResult { ModsDirectory = "", Mods = mods, DisabledFiles = disabled, Warnings = warnings };

        string[] files;
        try
        {
            if (!Directory.Exists(directory))
                return new InstalledModScanResult { ModsDirectory = directory, Mods = mods, DisabledFiles = disabled, Warnings = warnings };
            files = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            warnings.Add(new ModScanWarning
            {
                Reason = "mods-directory-unreadable",
                Message = $"无法读取 mods 目录「{directory}」：{ShortMessage(ex)}。已跳过已安装模组扫描。",
            });
            return new InstalledModScanResult { ModsDirectory = directory, Mods = mods, DisabledFiles = disabled, Warnings = warnings };
        }

        Array.Sort(files, (left, right) =>
        {
            int byName = string.Compare(Path.GetFileName(left), Path.GetFileName(right), StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.CompareOrdinal(left, right);
        });

        foreach (string path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = Path.GetFileName(path);
            if (fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            {
                disabled.Add(fileName);
                continue;
            }
            if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

            JarReadResult read;
            try
            {
                read = ModJarReader.ReadFile(path, fileName, limits, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add(new ModScanWarning
                {
                    FileName = fileName,
                    Reason = "unreadable-jar",
                    Message = $"模组文件「{fileName}」无法读取：{ShortMessage(ex)}。已忽略该文件。",
                });
                continue;
            }

            mods.AddRange(read.Mods);
            mods.AddRange(read.EmbeddedMods);
            foreach (JarWarning warning in read.Warnings)
            {
                warnings.Add(new ModScanWarning
                {
                    FileName = fileName,
                    EntryName = warning.EntryName,
                    Reason = warning.Reason,
                    Message = warning.Message,
                });
            }
        }

        return new InstalledModScanResult
        {
            ModsDirectory = directory,
            Mods = mods,
            DisabledFiles = disabled,
            Warnings = warnings,
        };
    }

    private static string ShortMessage(Exception ex)
    {
        string message = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length > 200 ? message[..200] : message;
    }
}
