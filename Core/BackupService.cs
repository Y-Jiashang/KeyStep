using System.IO;
using System.IO.Compression;

namespace KeyStep.Core;

/// <summary>
/// 数据备份：把数据目录里的 JSON 打成 ZIP。
/// 备份输出目录 backups 位于数据目录内，但打包时显式排除，避免把历史备份层层压缩进去。
/// </summary>
public static class BackupService
{
    public const string BackupFolder = "backups";
    private const string AutoPrefix = "KeyStep-auto-";

    public static string GetBackupDir(string dataDir) => Path.Combine(dataDir, BackupFolder);

    /// <summary>生成一份自动备份，返回 ZIP 路径。调用方负责先落盘并在后台线程调用。</summary>
    public static string CreateAutoBackup(string dataDir)
    {
        var dir = GetBackupDir(dataDir);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{AutoPrefix}{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        CreateZip(dataDir, path);
        return path;
    }

    /// <summary>把当前数据打包到用户指定路径（手动备份）。</summary>
    public static void CreateZipTo(string dataDir, string zipPath)
    {
        var full = Path.GetFullPath(zipPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(full)) File.Delete(full);
        CreateZip(dataDir, full);
    }

    private static void CreateZip(string dataDir, string zipPath)
    {
        var root = Path.GetFullPath(dataDir);
        var backupDir = Path.GetFullPath(GetBackupDir(dataDir));

        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(file);

            // 排除备份目录、正在写入的目标压缩包本身和临时文件。
            if (full.StartsWith(backupDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(full, Path.GetFullPath(zipPath), StringComparison.OrdinalIgnoreCase))
                continue;
            if (full.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;

            var entryName = Path.GetRelativePath(root, full).Replace('\\', '/');
            try
            {
                // 共享读写，降低与计数落盘并发时的占用冲突；单个文件失败不影响其余数据。
                using var inFs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                using var outStream = entry.Open();
                inFs.CopyTo(outStream);
            }
            catch (IOException) { /* 文件被短暂独占，跳过该文件 */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>仅保留最近 keep 份自动备份，删除更旧的；手动备份不处理。</summary>
    public static void PurgeOldAutoBackups(string dataDir, int keep)
    {
        if (keep <= 0) return;
        try
        {
            var dir = GetBackupDir(dataDir);
            if (!Directory.Exists(dir)) return;

            var old = Directory.GetFiles(dir, AutoPrefix + "*.zip")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Skip(keep)
                .ToList();

            foreach (var f in old)
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }
}
