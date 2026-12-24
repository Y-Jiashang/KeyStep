using System.IO;
using System.IO.Compression;

namespace KeyStep.Core;

/// <summary>
/// 手动 ZIP 备份：把数据目录里的文件打成 ZIP。
/// 若数据目录内存在 backups 子目录，打包时显式排除，避免把历史备份再次压缩进去。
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
