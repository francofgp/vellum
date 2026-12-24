using System.Globalization;

namespace Vellum.Cli.Commands.Manifest;

internal static class ByteSizeFormatter
{
    private const double KiB = 1024.0;
    private const double MiB = KiB * 1024.0;
    private const double GiB = MiB * 1024.0;
    private const double TiB = GiB * 1024.0;

    public static string Format(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        if (bytes < MiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / KiB:F2} KiB");
        }

        if (bytes < GiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / MiB:F2} MiB");
        }

        if (bytes < TiB)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / GiB:F2} GiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / TiB:F2} TiB");
    }

    public static string FormatWithExactBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Format(bytes)} ({bytes} B)");
    }
}
