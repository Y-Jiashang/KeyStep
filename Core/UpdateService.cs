using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KeyStep.Core;

/// <summary>一个可更新的 Release 信息。</summary>
public sealed record UpdateInfo(
    Version LatestVersion,
    string Tag,
    string Name,
    string Notes,
    string DownloadUrl,
    long Size);

/// <summary>
/// 检查 GitHub 最新 Release、下载安装包并拉起安装程序。
/// 仅访问公开仓库的 Release 接口与下载地址，不携带任何本机数据。
/// </summary>
public sealed class UpdateService
{
    private const string RepoApi = "https://api.github.com/repos/Y-Jiashang/KeyStep";
    private const string AssetNamePattern = "KeyStep-Setup";

    private static readonly HttpClient Http = CreateClient();

    public Version CurrentVersion { get; }

    public UpdateService(Version? current = null)
    {
        CurrentVersion = current ?? new Version(0, 0, 0);
    }

    private static HttpClient CreateClient()
    {
        // 默认使用系统代理（含 Clash/mihomo 等），跟随 GitHub 下载重定向。
        var handler = new HttpClientHandler { UseProxy = true, AllowAutoRedirect = true };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KeyStep-Updater");
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public bool IsNewer(UpdateInfo info) => info.LatestVersion > CurrentVersion;

    /// <summary>查询最新正式 Release；没有 Release 或缺少安装包资产时返回 null。</summary>
    public async Task<UpdateInfo?> CheckLatestAsync(CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync($"{RepoApi}/releases/latest",
            HttpCompletionOption.ResponseHeadersRead, ct);

        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"更新服务器返回 {(int)resp.StatusCode}，请稍后再试。");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString() ?? tag
            : tag;
        string body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString() ?? ""
            : "";

        string url = "";
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string assetName = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    assetName.Contains(AssetNamePattern, StringComparison.OrdinalIgnoreCase))
                {
                    url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var sv) ? sv : 0;
                    break;
                }
            }
        }

        var version = ParseTag(tag);
        if (version == null || string.IsNullOrEmpty(url))
            return null;

        return new UpdateInfo(version, tag, name, body, url, size);
    }

    /// <summary>下载安装包到本地，带 0~1 进度；先写 .tmp 再原子改名，避免半成品被当成完整包。</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, string destPath,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmp = destPath + ".tmp";

        using (var resp = await Http.GetAsync(info.DownloadUrl,
                   HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long? total = resp.Content.Headers.ContentLength;

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);

            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                if (total is > 0)
                    progress?.Report(Math.Clamp(received / (double)total.Value, 0, 1));
            }
        }

        if (File.Exists(destPath))
        {
            try { File.Delete(destPath); } catch { }
        }
        File.Move(tmp, destPath, overwrite: true);
        progress?.Report(1);
        return destPath;
    }

    /// <summary>拉起 Inno 安装包（静默进度、自动关闭占用进程、不重启系统）。</summary>
    public static Process LaunchInstaller(string installerPath)
    {
        if (!File.Exists(installerPath))
            throw new FileNotFoundException("安装包不存在", installerPath);

        var psi = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = "/SILENT /NORESTART /CLOSEAPPLICATIONS",
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath) ?? ""
        };
        return Process.Start(psi) ?? throw new InvalidOperationException("无法启动安装程序。");
    }

    public static string GetDownloadPath(string tag)
    {
        var safeTag = Regex.Replace(tag, @"[^0-9A-Za-z._-]", "_");
        var dir = Path.Combine(Path.GetTempPath(), "KeyStep-update");
        return Path.Combine(dir, $"KeyStep-Setup-{safeTag}.exe");
    }

    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var match = Regex.Match(tag.Trim().TrimStart('v', 'V'), @"^\d+(\.\d+){1,3}");
        return match.Success && Version.TryParse(match.Value, out var v) ? v : null;
    }
}
