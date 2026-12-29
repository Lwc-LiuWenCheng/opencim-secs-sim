using System.Globalization;
using System.Reflection;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli;

internal sealed class ParsedArgs
{
    private static readonly HashSet<string> BooleanOptions = new(StringComparer.Ordinal) { "pretty", "help" };

    public required string Command { get; init; }

    public required IReadOnlyList<string> Positionals { get; init; }

    public required IReadOnlyDictionary<string, string> Options { get; init; }

    public bool Pretty => Options.ContainsKey("pretty");

    public bool Help => Options.ContainsKey("help");

    public string? Option(string name) => Options.TryGetValue(name, out var value) ? value : null;

    public string RequireOption(string name)
        => Option(name) ?? throw CliException.Usage($"缺少必需选项 --{name}。");

    public void EnsureOptions(params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal) { "instance", "pretty", "help" };
        foreach (var name in Options.Keys)
        {
            if (!set.Contains(name))
            {
                throw CliException.Usage($"命令 {Command} 不支持选项 --{name}。");
            }
        }
    }

    public void RequirePositionals(int min, int max)
    {
        if (Positionals.Count < min || Positionals.Count > max)
        {
            throw CliException.Usage($"命令 {Command} 的位置参数数量不正确。");
        }
    }

    public static ParsedArgs Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return new ParsedArgs { Command = "help", Positionals = [], Options = new Dictionary<string, string>() };
        }

        var first = args[0];
        if (first is "-h" or "--help" or "help")
        {
            return new ParsedArgs { Command = "help", Positionals = [], Options = new Dictionary<string, string>() };
        }

        if (first is "--version" or "version")
        {
            return new ParsedArgs { Command = "version", Positionals = [], Options = new Dictionary<string, string>() };
        }

        if (first.StartsWith('-'))
        {
            throw CliException.Usage($"未知全局选项：{first}");
        }

        var positionals = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "-h")
            {
                options["help"] = "true";
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var body = token[2..];
                if (body.Length == 0)
                {
                    throw CliException.Usage("无效选项 '--'。");
                }

                string name;
                string? value = null;
                var equals = body.IndexOf('=');
                if (equals >= 0)
                {
                    name = body[..equals];
                    value = body[(equals + 1)..];
                }
                else
                {
                    name = body;
                }

                if (BooleanOptions.Contains(name))
                {
                    if (value is not null && value is not "true" and not "false")
                    {
                        throw CliException.Usage($"选项 --{name} 不接受值 '{value}'。");
                    }

                    options[name] = value ?? "true";
                    continue;
                }

                if (value is null)
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw CliException.Usage($"选项 --{name} 需要一个值。");
                    }

                    value = args[++i];
                }

                options[name] = value;
                continue;
            }

            positionals.Add(token);
        }

        return new ParsedArgs { Command = first, Positionals = positionals, Options = options };
    }
}

public static class CliApp
{
    private const string UsageText = """
        secssim - OpenCIM SECS-SIM 本地宿主与客户端

        用法：
          secssim start --config <配置文件> [--log <日志路径>] [--instance <实例>] [--port <端口>]
          secssim serve --config <配置文件> [--log <日志路径>] [--instance <实例>] [--port <端口>]
          secssim stop|shutdown [--instance <实例>]
          secssim status [--instance <实例>]
          secssim ui [--instance <实例>]
          secssim validate <配置文件>
          secssim open [profile] [--instance <实例>]
          secssim state [sessionId] [--instance <实例>]
          secssim send <sessionId> <name> [--instance <实例>]
          secssim close <sessionId> [--instance <实例>]
          secssim flush [--instance <实例>]
          secssim logs [--kind K] [--session-id ID] [--stream N] [--function N] [--event E]
                       [--limit N] [--offset N] [--instance <实例>]
          secssim mcp [--instance <实例>]      # MCP stdio 服务（AI 主入口）
          secssim version | help

        全局选项：
          --instance <实例>   实例名，默认 default（也可用环境变量 SECSSIM_INSTANCE）
          --pretty            美化输出 JSON

        输出约定：
          除 mcp/help 外，stdout 输出单个 JSON 对象：
          成功 {"ok":true,"data":...}；失败 {"ok":false,"error":{"code","message","path?"}}
          退出码：0 成功；2 用法/配置错误；3 未找到；4 状态冲突/宿主不可用；1 内部错误
        """;

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        var pretty = args.Contains("--pretty", StringComparer.Ordinal);
        ParsedArgs parsed;
        try
        {
            parsed = ParsedArgs.Parse(args);
        }
        catch (CliException ex)
        {
            await WriteErrorAsync(stdout, ex, pretty).ConfigureAwait(false);
            return ex.ExitCode;
        }

        pretty = parsed.Pretty;
        if (parsed.Command == "help" || parsed.Help)
        {
            await stdout.WriteLineAsync(UsageText).ConfigureAwait(false);
            await stdout.FlushAsync().ConfigureAwait(false);
            return 0;
        }

        try
        {
            var instance = ResolveInstance(parsed);
            var data = await DispatchAsync(parsed, instance, stdout, stderr, cancellationToken).ConfigureAwait(false);
            if (parsed.Command is "serve" or "__serve")
            {
                return 0;
            }

            await WriteSuccessAsync(stdout, data, pretty).ConfigureAwait(false);
            return 0;
        }
        catch (CliException ex)
        {
            await WriteErrorAsync(stdout, ex, pretty).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (OperationCanceledException)
        {
            var error = new CliException("timeout", $"命令 {parsed.Command} 已取消。", 4);
            await WriteErrorAsync(stdout, error, pretty).ConfigureAwait(false);
            return error.ExitCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = CliException.FromException(ex, $"命令 {parsed.Command} 失败");
            await WriteErrorAsync(stdout, error, pretty).ConfigureAwait(false);
            return error.ExitCode;
        }
    }

    private static async Task<object?> DispatchAsync(
        ParsedArgs parsed,
        string instance,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        switch (parsed.Command)
        {
            case "version":
            {
                parsed.EnsureOptions();
                var version = typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? typeof(CliApp).Assembly.GetName().Version?.ToString()
                    ?? "unknown";
                return new VersionResponse("secssim", version);
            }

            case "validate":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(1, 1);
                var configPath = Path.GetFullPath(parsed.Positionals[0]);
                SecsSimConfig config;
                try
                {
                    config = await SecsSimConfigLoader.LoadFileAsync(configPath, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw CliException.FromException(ex, "配置校验失败");
                }

                return new ValidateResponse(configPath, ConfigView.Summarize(config));
            }

            case "start":
            {
                parsed.EnsureOptions("config", "log", "port");
                parsed.RequirePositionals(0, 0);
                var configPath = parsed.RequireOption("config");
                var logPath = parsed.Option("log");
                var port = ParsePort(parsed.Option("port"));
                return await DaemonLauncher.StartAsync(instance, configPath, logPath, port, cancellationToken).ConfigureAwait(false);
            }

            case "serve":
            case "__serve":
            {
                parsed.EnsureOptions("config", "log", "port", "token");
                parsed.RequirePositionals(0, 0);
                var detached = parsed.Command == "__serve";
                await RunServeAsync(parsed, instance, stdout, stderr, detached, cancellationToken).ConfigureAwait(false);
                return null;
            }

            case "stop":
            case "shutdown":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                return await DaemonLauncher.StopAsync(instance, cancellationToken).ConfigureAwait(false);
            }

            case "status":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                using var client = HostClient.Connect(instance);
                return await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }

            case "ui":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                using var client = HostClient.Connect(instance);
                var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                return new UiResponse(instance, status.UiUrl);
            }

            case "open":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 1);
                using var client = HostClient.Connect(instance);
                var profile = parsed.Positionals.Count == 1 ? parsed.Positionals[0] : null;
                return await client.OpenSessionAsync(profile, cancellationToken).ConfigureAwait(false);
            }

            case "state":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 1);
                using var client = HostClient.Connect(instance);
                if (parsed.Positionals.Count == 1)
                {
                    return await client.GetSessionAsync(parsed.Positionals[0], cancellationToken).ConfigureAwait(false);
                }

                return new SessionsResponse(await client.ListSessionsAsync(cancellationToken).ConfigureAwait(false));
            }

            case "send":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(2, 2);
                using var client = HostClient.Connect(instance);
                return await client.SendAsync(parsed.Positionals[0], parsed.Positionals[1], cancellationToken).ConfigureAwait(false);
            }

            case "close":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(1, 1);
                using var client = HostClient.Connect(instance);
                return await client.CloseSessionAsync(parsed.Positionals[0], cancellationToken).ConfigureAwait(false);
            }

            case "flush":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                using var client = HostClient.Connect(instance);
                return await client.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            case "logs":
            {
                parsed.EnsureOptions("kind", "session-id", "stream", "function", "event", "limit", "offset");
                parsed.RequirePositionals(0, 0);
                var filter = new SecsSimLogFilter
                {
                    Kind = NullIfEmpty(parsed.Option("kind")),
                    SessionId = NullIfEmpty(parsed.Option("session-id")),
                    Stream = ParseOptionalInt(parsed.Option("stream"), "stream", 0, 127),
                    Function = ParseOptionalInt(parsed.Option("function"), "function", 0, 255),
                    Event = NullIfEmpty(parsed.Option("event")),
                };
                var limit = ParseOptionalInt(parsed.Option("limit"), "limit", 1, 5000) ?? 200;
                var offset = ParseOptionalInt(parsed.Option("offset"), "offset", 0, int.MaxValue) ?? 0;
                using var client = HostClient.Connect(instance);
                return await client.ReadLogsAsync(filter, limit, offset, cancellationToken).ConfigureAwait(false);
            }

            default:
                throw CliException.Usage($"未知命令：{parsed.Command}");
        }
    }

    private static async Task RunServeAsync(
        ParsedArgs parsed,
        string instance,
        TextWriter stdout,
        TextWriter stderr,
        bool detached,
        CancellationToken cancellationToken)
    {
        var configPath = parsed.RequireOption("config");
        var logPath = parsed.Option("log");
        var port = ParsePort(parsed.Option("port"));
        var token = parsed.Option("token");
        HostServer? server = null;
        try
        {
            server = await HostServer.StartAsync(
                new HostServerOptions(instance, configPath, logPath, port, token),
                cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync(CliJson.SerializeSuccess(server.BuildStatus(), parsed.Pretty)).ConfigureAwait(false);
            await stdout.FlushAsync().ConfigureAwait(false);
            using var registration = cancellationToken.Register(() => { _ = server.StopAsync(); });
            await server.WaitForShutdownAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (detached && ex is not CliException)
        {
            RuntimeStore.WriteStartupError(instance, CliException.FromException(ex, "启动宿主失败"));
            _ = stderr;
            throw;
        }
        catch (CliException ex) when (detached)
        {
            RuntimeStore.WriteStartupError(instance, ex);
            _ = stderr;
            throw;
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string ResolveInstance(ParsedArgs parsed)
    {
        var instance = parsed.Option("instance");
        if (string.IsNullOrEmpty(instance))
        {
            instance = Environment.GetEnvironmentVariable("SECSSIM_INSTANCE");
        }

        instance = string.IsNullOrEmpty(instance) ? RuntimeStore.DefaultInstance : instance;
        RuntimeStore.ValidateInstance(instance);
        return instance;
    }

    private static int ParsePort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw CliException.Usage("port 必须是 1–65535 的整数。");
        }

        return port;
    }

    private static int? ParseOptionalInt(string? value, string name, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return parsed;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static async Task WriteSuccessAsync(TextWriter stdout, object? data, bool pretty)
    {
        await stdout.WriteLineAsync(CliJson.SerializeSuccess(data, pretty)).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(TextWriter stdout, CliException error, bool pretty)
    {
        await stdout.WriteLineAsync(CliJson.SerializeError(error.ToApiError(), pretty)).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }
}
