namespace KeyStep.UI;

/// <summary>界面数字缩写。</summary>
public static class UiFormat
{
    public static string Compact(long n)
    {
        if (n < 1000) return n.ToString();
        if (n < 10_000) return (n / 1000.0).ToString("0.0") + "k";
        if (n < 100_000_000) return (n / 10000.0).ToString("0.0") + "w";
        return (n / 100_000_000.0).ToString("0.0") + "亿";
    }
}
