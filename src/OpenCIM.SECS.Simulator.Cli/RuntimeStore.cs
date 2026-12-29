using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCim.Secs.Simulator.Cli;

internal sealed record HostMetadata(
    string Instance,
    int Pid,
    int Port,
    string Token,
    string ConfigPath,
    string LogPath,
    string StartedAt)
{
    [JsonIgnore]
    public string Url => $"http://127.0.0.1:{Port}/";

    [JsonIgnore]
    public string UiUrl => $"{Url}#token={Token}";
}

internal sealed record StartupErrorFile(string Code, string Message, string? Path, int ExitCode);

internal static class RuntimeStore
{
    public const string DefaultInstance = "default";

    public static string RuntimeDirectory
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("SECSSIM_HOME");
            string directory;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                directory = Path.GetFullPath(configured);
            }
            else
            {
                var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                directory = !string.IsNullOrWhiteSpace(xdg)
                    ? Path.Combine(xdg, "secssim")
                    : Path.Combine(Path.GetTempPath(), "secssim-" + SanitizeUserName(Environment.UserName));
            }

            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return directory;
        }
    }

    public static void ValidateInstance(string? instance)
    {
        if (string.IsNullOrEmpty(instance))
        {
            throw CliException.Usage("实例名不能为空。");
        }

        if (instance.Length > 64 || instance.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')))
        {
            throw CliException.Usage($"实例名只能包含字母、数字、'.'、'_'、'-'，最长 64：{instance}");
        }
    }

    public static string MetadataPath(string instance) => Path.Combine(RuntimeDirectory, instance + ".host.json");

    public static string ErrorPath(string instance) => Path.Combine(RuntimeDirectory, instance + ".error.json");

    public static string DaemonLogPath(string instance) => Path.Combine(RuntimeDirectory, instance + ".daemon.log");

    public static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    public static string FormatNow() => DateTimeOffset.Now.ToString("O");

    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static void WriteMetadata(HostMetadata metadata)
    {
        var path = MetadataPath(metadata.Instance);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, CliJson.Serialize(metadata));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, path, overwrite: true);
    }

    public static HostMetadata? ReadMetadata(string instance)
    {
        var path = MetadataPath(instance);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var metadata = CliJson.Deserialize<HostMetadata>(File.ReadAllText(path));
            if (metadata is null)
            {
                return null;
            }

            return metadata;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static HostMetadata? ReadLiveMetadata(string instance, bool cleanupStale = true)
    {
        var metadata = ReadMetadata(instance);
        if (metadata is null)
        {
            return null;
        }

        if (!IsProcessAlive(metadata.Pid))
        {
            if (cleanupStale)
            {
                TryDelete(MetadataPath(instance));
            }

            return null;
        }

        return metadata;
    }

    public static void DeleteMetadata(string instance) => TryDelete(MetadataPath(instance));

    public static void DeleteError(string instance) => TryDelete(ErrorPath(instance));

    public static void WriteStartupError(string instance, CliException error)
    {
        var file = new StartupErrorFile(error.Code, error.Message, error.Path, error.ExitCode);
        var path = ErrorPath(instance);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, CliJson.Serialize(file));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, path, overwrite: true);
    }

    public static StartupErrorFile? ReadStartupError(string instance)
    {
        var path = ErrorPath(instance);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return CliJson.Deserialize<StartupErrorFile>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    public static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string SanitizeUserName(string name)
    {
        var chars = name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray();
        return chars.Length == 0 ? "user" : new string(chars);
    }
}
