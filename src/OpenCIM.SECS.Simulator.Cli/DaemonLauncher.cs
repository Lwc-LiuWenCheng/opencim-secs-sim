using System.Diagnostics;

namespace OpenCim.Secs.Simulator.Cli;

internal static class DaemonLauncher
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);

    public static async Task<HostStatus> StartAsync(
        string instance,
        string configPath,
        string? logPath,
        int port,
        CancellationToken cancellationToken = default)
    {
        RuntimeStore.ValidateInstance(instance);
        if (!OperatingSystem.IsWindows() && !File.Exists("/bin/sh"))
        {
            throw new CliException("unsupported_platform", "后台启动需要 /bin/sh；可改用 secssim serve 前台运行。", 4);
        }

        var existing = RuntimeStore.ReadLiveMetadata(instance);
        if (existing is not null)
        {
            try
            {
                using var probe = HostClient.Connect(instance);
                await probe.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                throw new CliException("already_started", $"实例 '{instance}' 已在运行（pid {existing.Pid}）。", 4);
            }
            catch (CliException ex) when (ex.Code == "daemon_unavailable" || ex.Code == "not_started")
            {
                RuntimeStore.DeleteMetadata(instance);
            }
        }

        RuntimeStore.DeleteError(instance);
        var daemonLog = RuntimeStore.DaemonLogPath(instance);
        RuntimeStore.TryDelete(daemonLog);
        var absoluteConfig = Path.GetFullPath(configPath);
        var absoluteLog = string.IsNullOrWhiteSpace(logPath) ? null : Path.GetFullPath(logPath);
        var (exe, prefixArgs) = ResolveSelfCommand();
        var childArgs = new List<string>();
        childArgs.AddRange(prefixArgs);
        childArgs.Add("__serve");
        childArgs.Add("--config");
        childArgs.Add(absoluteConfig);
        if (absoluteLog is not null)
        {
            childArgs.Add("--log");
            childArgs.Add(absoluteLog);
        }

        childArgs.Add("--instance");
        childArgs.Add(instance);
        if (port > 0)
        {
            childArgs.Add("--port");
            childArgs.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (OperatingSystem.IsWindows())
        {
            var direct = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.CurrentDirectory,
            };
            foreach (var argument in childArgs)
            {
                direct.ArgumentList.Add(argument);
            }

            Process.Start(direct);
        }
        else
        {
            var shell = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.CurrentDirectory,
            };
            shell.ArgumentList.Add("-c");
            shell.ArgumentList.Add("log=\"$1\"; shift; nohup \"$@\" >>\"$log\" 2>&1 </dev/null &");
            shell.ArgumentList.Add("secssim-launcher");
            shell.ArgumentList.Add(daemonLog);
            shell.ArgumentList.Add(exe);
            foreach (var argument in childArgs)
            {
                shell.ArgumentList.Add(argument);
            }

            using var launcher = Process.Start(shell)
                ?? throw new CliException("internal_error", "无法启动后台宿主进程。", 1);
            await launcher.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (launcher.ExitCode != 0)
            {
                var logText = File.Exists(daemonLog) ? await File.ReadAllTextAsync(daemonLog, cancellationToken).ConfigureAwait(false) : string.Empty;
                throw new CliException(
                    "internal_error",
                    $"后台宿主启动失败（shell 退出码 {launcher.ExitCode}）：{logText.Trim()}",
                    1);
            }
        }

        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startupError = RuntimeStore.ReadStartupError(instance);
            if (startupError is not null)
            {
                RuntimeStore.DeleteError(instance);
                throw new CliException(startupError.Code, startupError.Message, startupError.ExitCode, startupError.Path);
            }

            if (RuntimeStore.ReadLiveMetadata(instance) is { } metadata && RuntimeStore.IsProcessAlive(metadata.Pid))
            {
                try
                {
                    using var client = HostClient.Connect(instance);
                    return await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CliException ex) when (ex.Code == "daemon_unavailable")
                {
                }
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        var tail = File.Exists(daemonLog)
            ? (await File.ReadAllTextAsync(daemonLog, cancellationToken).ConfigureAwait(false)).Trim()
            : string.Empty;
        throw new CliException(
            "timeout",
            $"等待实例 '{instance}' 启动超时（{StartupTimeout.TotalSeconds:0}s）。{(tail.Length > 0 ? "宿主日志：" + tail : string.Empty)}",
            4);
    }

    public static async Task<ShutdownResponse> StopAsync(string instance, CancellationToken cancellationToken = default)
    {
        var metadata = RuntimeStore.ReadLiveMetadata(instance);
        if (metadata is null)
        {
            return new ShutdownResponse(false, instance);
        }

        try
        {
            using var client = HostClient.Connect(instance);
            await client.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CliException ex) when (ex.Code == "daemon_unavailable" || ex.Code == "not_started")
        {
            if (!RuntimeStore.IsProcessAlive(metadata.Pid))
            {
                RuntimeStore.DeleteMetadata(instance);
            }

            return new ShutdownResponse(false, instance);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (!File.Exists(RuntimeStore.MetadataPath(instance)) || !RuntimeStore.IsProcessAlive(metadata.Pid))
            {
                RuntimeStore.DeleteMetadata(instance);
                return new ShutdownResponse(true, instance);
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        if (!RuntimeStore.IsProcessAlive(metadata.Pid))
        {
            RuntimeStore.DeleteMetadata(instance);
        }

        return new ShutdownResponse(true, instance);
    }

    private static (string Exe, IReadOnlyList<string> PrefixArgs) ResolveSelfCommand()
    {
        var processPath = Environment.ProcessPath
            ?? throw new CliException("internal_error", "无法定位当前可执行文件。", 1);
        var name = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Environment.GetCommandLineArgs().FirstOrDefault();
            if (string.IsNullOrEmpty(entry))
            {
                throw new CliException("internal_error", "无法定位当前程序集路径。", 1);
            }

            return (processPath, [entry]);
        }

        return (processPath, []);
    }
}
