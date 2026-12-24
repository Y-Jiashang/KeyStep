using System.Net.NetworkInformation;

namespace KeyStep.Core;

/// <summary>
/// 通过网卡 IPv4 字节计数估算实时上下行速率。
/// 只读取系统流量计数器，不抓包、不记录内容。
/// </summary>
public sealed class NetSpeedSampler
{
    private long _lastRecv;
    private long _lastSent;
    private DateTime _lastTime;
    private bool _initialized;

    // 枚举网卡（GetAllNetworkInterfaces）开销较大且 HUD 每 ~0.6s 采样一次，
    // 在装有虚拟网卡/代理网卡的机器上会反复查询系统表。缓存活动网卡，仅定时刷新。
    private NetworkInterface[]? _activeNics;
    private DateTime _nicRefreshedAt = DateTime.MinValue;
    private static readonly TimeSpan NicCacheTtl = TimeSpan.FromSeconds(30);

    private NetworkInterface[] GetActiveNics()
    {
        var now = DateTime.UtcNow;
        if (_activeNics == null || now - _nicRefreshedAt > NicCacheTtl)
        {
            _activeNics = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .ToArray();
            _nicRefreshedAt = now;
        }
        return _activeNics;
    }

    /// <summary>采样一次，返回 (下行字节/秒, 上行字节/秒)。首次调用返回 0。</summary>
    public (double DownBytesPerSec, double UpBytesPerSec) Sample()
    {
        long recv = 0, sent = 0;

        try
        {
            foreach (var ni in GetActiveNics())
            {
                var st = ni.GetIPv4Statistics();
                recv += st.BytesReceived;
                sent += st.BytesSent;
            }
        }
        catch
        {
            // 网卡状态异常时丢弃缓存，下轮重新枚举。
            _activeNics = null;
            return (0, 0);
        }

        var now = DateTime.UtcNow;

        if (!_initialized)
        {
            _initialized = true;
            _lastRecv = recv;
            _lastSent = sent;
            _lastTime = now;
            return (0, 0);
        }

        double seconds = (now - _lastTime).TotalSeconds;
        _lastTime = now;

        if (seconds <= 0.05) return (0, 0);

        // 网卡重启/计数器归零会产生负差值，钳为 0。
        double down = Math.Max(0, recv - _lastRecv) / seconds;
        double up = Math.Max(0, sent - _lastSent) / seconds;

        _lastRecv = recv;
        _lastSent = sent;

        return (down, up);
    }

    /// <summary>把字节/秒格式化为易读速率。</summary>
    public static string Format(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:0.0} K/s";
        return $"{bytesPerSec / 1024 / 1024:0.00} M/s";
    }
}
