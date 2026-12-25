using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 本次运行期间文件工具写入的原文快照：界面据此提供「撤销这次写入」。
/// 只存在内存里（不落盘，避免把文件内容再复制一份到会话）；撤销前会确认文件仍是写入后的样子，
/// 若之后又被改过就拒绝，绝不覆盖更新的内容。
/// </summary>
public static class AgentWriteUndo
{
    private sealed record Snapshot(string FullPath, string? Before, string After, Encoding Encoding);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Snapshot> Snapshots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>记录一次成功写入；路径必须在工作目录内。</summary>
    public static void Record(string root, string fullPath, string? before, string after, Encoding encoding)
    {
        try
        {
            string full = Path.GetFullPath(fullPath);
            if (!AgentWorkspace.IsInside(root, full)) return;
            lock (Gate) Snapshots[full] = new Snapshot(full, before, after, encoding);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
        }
    }

    public static bool CanUndo(string root, string relativeOrFullPath)
    {
        try
        {
            string full = AgentWorkspace.ResolveFile(root, relativeOrFullPath);
            lock (Gate) return Snapshots.ContainsKey(full);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>撤销一次写入：新建的删掉，修改过的写回原文；文件已被改动时拒绝。</summary>
    public static bool TryUndo(string root, string relativeOrFullPath, out string message)
    {
        message = string.Empty;
        string full;
        try
        {
            full = AgentWorkspace.ResolveFile(root, relativeOrFullPath);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            message = error.Message;
            return false;
        }

        Snapshot? snapshot;
        lock (Gate) Snapshots.TryGetValue(full, out snapshot);
        if (snapshot is null)
        {
            message = L.T("Agent.Undo.NoRecord", "没有可撤销的写入记录。");
            return false;
        }

        try
        {
            string relative = AgentWorkspace.Relative(root, full);
            if (!File.Exists(full))
            {
                message = L.T("Agent.Undo.Missing", "文件已不存在，无法撤销。");
                return false;
            }

            string current = File.ReadAllText(full);
            if (!string.Equals(current, snapshot.After, StringComparison.Ordinal))
            {
                message = L.T("Agent.Undo.Changed", "文件在那之后又被改动了，无法自动撤销。请先确认当前内容。");
                return false;
            }

            if (snapshot.Before is null)
            {
                File.Delete(full);
                message = L.T("Agent.Undo.Removed", "已撤销新建：{0} 已删除。", relative);
            }
            else
            {
                File.WriteAllText(full, snapshot.Before, snapshot.Encoding);
                message = L.T("Agent.Undo.Restored", "已撤销对 {0} 的写入，文件已恢复。", relative);
            }

            lock (Gate) Snapshots.Remove(full);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            message = error.Message;
            return false;
        }
    }

    /// <summary>切换/清空会话时丢弃旧快照，避免把按钮对应到别的对话的写入。</summary>
    public static void Clear()
    {
        lock (Gate) Snapshots.Clear();
    }
}
