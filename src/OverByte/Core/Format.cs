using System.Globalization;

namespace OverByte.Core;

public static class Format
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Size(long bytes)
    {
        if (bytes < 1024) return bytes.ToString("N0", CultureInfo.CurrentCulture) + " B";
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        string fmt = v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00";
        return v.ToString(fmt, CultureInfo.CurrentCulture) + " " + Units[u];
    }

    public static string Count(long n) => n.ToString("N0", CultureInfo.CurrentCulture);

    public static string Percent(double fraction) =>
        fraction >= 0.995 ? "100%" :
        fraction >= 0.1 ? (fraction * 100).ToString("0", CultureInfo.CurrentCulture) + "%" :
        fraction >= 0.001 ? (fraction * 100).ToString("0.0", CultureInfo.CurrentCulture) + "%" :
        "<0.1%";

    public static string Duration(TimeSpan t) =>
        t.TotalSeconds < 60
            ? t.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture) + " s"
            : $"{(int)t.TotalMinutes}m {t.Seconds:00}s";
}
