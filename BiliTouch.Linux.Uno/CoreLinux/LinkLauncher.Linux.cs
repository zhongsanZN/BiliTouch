using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace BiliTouch.Services;

public static class LinkLauncher
{
    public static bool IsWebUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    public static bool OpenInSystemBrowser(string? url)
    {
        if (!IsWebUrl(url)) return false;
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(url!);
                Process.Start(psi);
                return true;
            }
            Process.Start(new ProcessStartInfo(url!) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    public static bool OpenInExplorer(string? path, bool selectItem = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var target = selectItem && File.Exists(path) ? (Path.GetDirectoryName(path) ?? path) : path;
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(target);
                Process.Start(psi);
                return true;
            }
            var winPsi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (selectItem) winPsi.Arguments = $"/select,\"{path.Replace("\"", "")}\"";
            else winPsi.ArgumentList.Add(path);
            Process.Start(winPsi);
            return true;
        }
        catch { return false; }
    }
}
