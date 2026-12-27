using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace DatasetStudio.Web.Hosting;

public static class PortSelector
{
    public static int PickPort(int preferredPort)
    {
        if (preferredPort <= 0 || preferredPort > 65535)
        {
            return 0;
        }

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, preferredPort);
            listener.Start();
            listener.Stop();
            return preferredPort;
        }
        catch (SocketException)
        {
            return 0;
        }
    }
}

public static class DesktopLauncher
{
    public const string SingleInstanceMutexName = @"Global\DatasetStudio.SingleInstance";
    private const string LocalFallbackMutexName = @"Local\DatasetStudio.SingleInstance";

    public static string ResolveDataRoot()
    {
        var envDir = Environment.GetEnvironmentVariable("DATASETSTUDIO_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return envDir;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DatasetStudio");
    }

    public static string GetInstanceFilePath() => Path.Combine(ResolveDataRoot(), "instance.json");

    public static bool HasNoBrowserArg(string[] args) =>
        args.Any(a => string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase));

    public static bool HasExplicitUrlsArg(string[] args, IConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(configuration["urls"]))
        {
            return true;
        }

        return args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryAcquireSingleInstance(out Mutex? mutex)
    {
        try
        {
            mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                return false;
            }

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            mutex = new Mutex(initiallyOwned: true, LocalFallbackMutexName, out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                return false;
            }

            return true;
        }
    }

    public static async Task<bool> TryOpenExistingInstanceAsync(string instanceFilePath)
    {
        for (var i = 0; i < 8; i++)
        {
            if (File.Exists(instanceFilePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(instanceFilePath);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("url", out var urlProp))
                    {
                        var url = urlProp.GetString();
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            OpenBrowser(url);
                            return true;
                        }
                    }
                }
                catch
                {
                    // Instance file may still be flushing; retry briefly.
                }
            }

            await Task.Delay(250);
        }

        return false;
    }

    public static async Task WriteInstanceFileAsync(string instanceFilePath, string url)
    {
        try
        {
            var dir = Path.GetDirectoryName(instanceFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = new
            {
                url,
                pid = Environment.ProcessId,
                startedAt = DateTimeOffset.UtcNow
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(instanceFilePath, json);
        }
        catch
        {
            // Non-fatal; app continues running.
        }
    }

    public static void DeleteInstanceFile(string instanceFilePath)
    {
        try
        {
            if (File.Exists(instanceFilePath))
            {
                File.Delete(instanceFilePath);
            }
        }
        catch
        {
            // Ignore cleanup errors during shutdown.
        }
    }

    public static string? GetListeningUrl(IServiceProvider services)
    {
        var server = services.GetService<IServer>();
        var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is null || addresses.Count == 0)
        {
            return null;
        }

        var preferred = addresses.FirstOrDefault(a => a.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
            ?? addresses.FirstOrDefault(a => a.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
            ?? addresses.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(preferred))
        {
            return null;
        }

        return preferred.Replace("http://[::]:", "http://127.0.0.1:")
            .Replace("http://0.0.0.0:", "http://127.0.0.1:")
            .Replace("http://+:", "http://127.0.0.1:");
    }

    public static void OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore if the environment cannot launch a browser.
        }
    }

    public static void PrintBanner(string url, string dataRoot, bool browserOpened)
    {
        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine("  Dataset Studio");
        Console.WriteLine($"  URL       : {url}");
        Console.WriteLine($"  Data Root : {dataRoot}");
        Console.WriteLine($"  Browser   : {(browserOpened ? "Launched automatically" : "Disabled (--no-browser)")}");
        Console.WriteLine("  Press Ctrl+C to stop.");
        Console.WriteLine("============================================================");
        Console.WriteLine();
    }
}
