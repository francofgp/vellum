using System.Diagnostics;

namespace Vellum.Cli.Commands.Serve;

public interface IBrowserLauncher
{
    bool TryOpen(Uri url, out string? errorMessage);
}

public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    public bool TryOpen(Uri url, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(url);

        if (!string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = $"Refusing to open non-HTTP URL '{url}'.";
            return false;
        }

        try
        {
            ProcessStartInfo startInfo;
            if (OperatingSystem.IsWindows())
            {
                startInfo = new ProcessStartInfo(url.AbsoluteUri)
                {
                    UseShellExecute = true
                };
            }
            else if (OperatingSystem.IsMacOS())
            {
                startInfo = new ProcessStartInfo("open")
                {
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(url.AbsoluteUri);
            }
            else
            {
                startInfo = new ProcessStartInfo("xdg-open")
                {
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(url.AbsoluteUri);
            }

            Process.Start(startInfo);
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }
}
