using System.IO;
using System.IO.Compression;

namespace KeyStep.Core;

/// <summary>
/// 手动 ZIP 备份与恢复：把数据目录里的文件打成 ZIP，或从 ZIP 还原。
/// 备份/恢复均显式排除 backups 子目录，避免把历史备份反复压缩或覆盖。
/// </summary>
public static class BackupService
{
    public const string BackupFolder = "backups";

    public static string GetBackupDir(string dataDir) => Path.Combine(dataDir, BackupFolder);

    /// <summary>把当前数据打包到用户指定路径。</summary>
    public static void CreateZipTo(string dataDir, string zipPath)
    {
        var full = Path.GetFullPath(zipPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(full)) File.Delete(full);
        CreateZip(dataDir, full);
    }

    /// <summary>恢复前在 backups 目录留一份当前数据的安全包，返回该包路径。</summary>
    public static string CreateSafetyZip(string dataDir)
    {
        var dir = GetBackupDir(dataDir);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        CreateZip(dataDir, path);
        return path;
    }

    /// <summary>
    /// 校验并把备份 ZIP 解压覆盖到数据目录。
    /// 仅接受看起来像 KeyStep 备份的包；跳过 backups 目录与临时文件，并拦截 zip-slip 越界路径。
    /// </summary>
    public static void RestoreZip(string dataDir, string zipPath)
    {
        var root = Path.GetFullPath(dataDir);
        Directory.CreateDirectory(root);
        var backupDir = Path.GetFullPath(GetBackupDir(dataDir));

        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        bool looksValid = zip.Entries.Any(e =>
            !string.IsNullOrEmpty(e.Name) &&
            (string.Equals(e.FullName, "settings.json", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(e.FullName, "lifetime.json", StringComparison.OrdinalIgnoreCase) ||
             e.FullName.Replace('\\', '/').StartsWith("stats/", StringComparison.OrdinalIgnoreCase)));

        if (!looksValid)
            throw new InvalidDataException("这个 ZIP 里没有找到 KeyStep 数据（settings.json / lifetime.json / stats 目录），已取消恢复。");

        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项

            var relative = entry.FullName.Replace('\\', '/');
            if (relative.StartsWith(BackupFolder + "/", StringComparison.OrdinalIgnoreCase))
                continue; // 不用备份包里的历史备份覆盖本机 backups

            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue; // 拦截 ../ 越界

            if (target.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;

            var targetDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>统计数据目录占用与各类文件数量，用于设置页展示。</summary>
    public static StorageInfo GetStorageInfo(string dataDir)
    {
        long bytes = 0;
        int dayCount = 0, archiveCount = 0, backupCount = 0;

        try
        {
            if (!Directory.Exists(dataDir)) return new StorageInfo(0, 0, 0, 0);

            foreach (var f in Directory.EnumerateFiles(dataDir, "*", SearchOption.AllDirectories))
            {
                try { bytes += new FileInfo(f).Length; } catch { }
            }

            int CountJson(string dir) =>
                Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Length : 0;

            dayCount = CountJson(Path.Combine(dataDir, "stats"));
            archiveCount = CountJson(Path.Combine(dataDir, "archive"));
            backupCount = Directory.Exists(GetBackupDir(dataDir))
                ? Directory.GetFiles(GetBackupDir(dataDir), "*.zip").Length
                : 0;
        }
        catch { }

        return new StorageInfo(bytes, dayCount, archiveCount, backupCount);
    }

    public sealed record StorageInfo(long Bytes, int DayCount, int ArchiveCount, int BackupCount)
    {
        public string FormatBytes()
        {
            if (Bytes >= 1L * 1024 * 1024) return $"{Bytes / 1024.0 / 1024.0:0.0} MB";
            if (Bytes >= 1024) return $"{Bytes / 1024.0:0.0} KB";
            return $"{Bytes} B";
        }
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
}
