using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCim.Secs.Connector;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli;

internal sealed record HostServerOptions(
    string Instance,
    string ConfigPath,
    string? LogPath,
    int Port,
    string? Token = null,
    string? UiDirectory = null);

internal sealed class HostServer : IAsyncDisposable
{
    private const int DefaultLogLimit = 200;
    private const int MaxLogLimit = 5000;

    private readonly SecsSimulator _simulator;
    private readonly WebApplication _app;
    private readonly string _instance;
    private readonly string _configPath;
    private readonly string _logPath;
    private readonly string _token;
    private int _port;
    private readonly string _startedAt;
    private readonly string? _uiDirectory;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    private HostServer(
        SecsSimulator simulator,
        WebApplication app,
        string instance,
        string configPath,
        string logPath,
        string token,
        int port,
        string startedAt,
        string? uiDirectory)
    {
        _simulator = simulator;
        _app = app;
        _instance = instance;
        _configPath = configPath;
        _logPath = logPath;
        _token = token;
        _port = port;
        _startedAt = startedAt;
        _uiDirectory = uiDirectory;
    }

    public HostMetadata Metadata => new(_instance, Environment.ProcessId, _port, _token, _configPath, _logPath, _startedAt);

    private void SetPort(int port) => _port = port;

    public static async Task<HostServer> StartAsync(HostServerOptions options, CancellationToken cancellationToken = default)
    {
        RuntimeStore.ValidateInstance(options.Instance);
        var configPath = Path.GetFullPath(options.ConfigPath);
        var logPath = string.IsNullOrWhiteSpace(options.LogPath) ? null : Path.GetFullPath(options.LogPath);
        var uiDirectory = string.IsNullOrWhiteSpace(options.UiDirectory) ? null : Path.GetFullPath(options.UiDirectory);
        var token = options.Token ?? RuntimeStore.GenerateToken();
        var startedAt = RuntimeStore.FormatNow();

        SecsSimulator simulator;
        try
        {
            simulator = await SecsSimulator.CreateAsync(
                configPath,
                new SecsSimulatorOptions { LogPath = logPath },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw CliException.FromException(ex, "加载配置失败");
        }

        WebApplication? app = null;
        HostServer? server = null;
        var port = options.Port;
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [],
                ApplicationName = typeof(HostServer).Assembly.GetName().Name ?? "OpenCIM.SECS.Simulator.Cli",
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Listen(IPAddress.Loopback, options.Port);
            });

            app = builder.Build();
            server = new HostServer(
                simulator,
                app,
                options.Instance,
                configPath,
                simulator.LogPath,
                token,
                port,
                startedAt,
                uiDirectory);
            app.Run(server.HandleRequestAsync);
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
            if (!Uri.TryCreate(address, UriKind.Absolute, out var bound) || bound.Port <= 0)
            {
                throw new InvalidOperationException($"Kestrel 未返回监听地址（{address ?? "空"}）。");
            }

            port = bound.Port;
            server.SetPort(port);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (app is not null)
            {
                try
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError) when (disposeError is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            await simulator.DisposeAsync().ConfigureAwait(false);
            throw new CliException("bind_failed", $"无法监听 127.0.0.1:{options.Port}：{ex.Message}", 4);
        }
        catch (OperationCanceledException)
        {
            if (app is not null)
            {
                try
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError) when (disposeError is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            await simulator.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (server is null)
        {
            throw new InvalidOperationException("宿主未初始化。");
        }
        try
        {
            RuntimeStore.WriteMetadata(server.Metadata);
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return server;
    }

    public Task WaitForShutdownAsync() => _shutdownRequested.Task;

    public async Task StopAsync()
    {
        _shutdownRequested.TrySetResult();
        await DisposeAsync().ConfigureAwait(false);
    }

    public HostStatus BuildStatus()
    {
        var profiles = ConfigView.Summarize(_simulator.Config);
        var sessions = _simulator.Sessions
            .Select(session => ConfigView.ToSessionInfo(session, ResolveProfile(session.ProfileName)))
            .ToList();
        var metadata = Metadata;
        return new HostStatus(
            _instance,
            Environment.ProcessId,
            _port,
            metadata.Url,
            metadata.UiUrl,
            _configPath,
            _logPath,
            _startedAt,
            profiles,
            sessions);
    }

    public async ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            disposeTask = _disposeTask;
        }

        await disposeTask.ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        _lifetime.Cancel();
        RuntimeStore.DeleteMetadata(_instance);

        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _app.StopAsync(stopTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
        }

        try
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
        }

        await _simulator.DisposeAsync().ConfigureAwait(false);
    }

    private async Task HandleRequestAsync(HttpContext context)
    {
        try
        {
            var request = context.Request;
            var path = request.Path.Value ?? "/";
            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                await ServeStaticAsync(context, path).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(request))
            {
                await WriteErrorAsync(context, new CliException("unauthorized", "缺少或错误的访问令牌。", 4))
                    .ConfigureAwait(false);
                return;
            }

            if (path == "/api/status" && request.Method == "GET")
            {
                await WriteSuccessAsync(context, 200, BuildStatus()).ConfigureAwait(false);
                return;
            }

            if (path == "/api/sessions" && request.Method == "GET")
            {
                var sessions = _simulator.Sessions
                    .Select(session => ConfigView.ToSessionInfo(session, ResolveProfile(session.ProfileName)))
                    .ToList();
                await WriteSuccessAsync(context, 200, new SessionsResponse(sessions)).ConfigureAwait(false);
                return;
            }

            if (path == "/api/sessions" && request.Method == "POST")
            {
                await HandleOpenAsync(context).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/sessions/", StringComparison.Ordinal))
            {
                await HandleSessionRouteAsync(context, path["/api/sessions/".Length..]).ConfigureAwait(false);
                return;
            }

            if (path == "/api/flush" && request.Method == "POST")
            {
                await _simulator.FlushAsync(_lifetime.Token).ConfigureAwait(false);
                await WriteSuccessAsync(context, 200, new FlushResponse(true)).ConfigureAwait(false);
                return;
            }

            if (path == "/api/logs" && request.Method == "GET")
            {
                await HandleLogsAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/logs/stream" && request.Method == "GET")
            {
                await HandleLogStreamAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/shutdown" && request.Method == "POST")
            {
                await HandleShutdownAsync(context).ConfigureAwait(false);
                return;
            }

            await WriteErrorAsync(context, new CliException("not_found", $"未找到接口：{request.Method} {path}", 3))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = CliException.FromException(ex, "宿主处理请求失败");
            try
            {
                await WriteErrorAsync(context, error).ConfigureAwait(false);
            }
            catch (Exception writeError) when (writeError is IOException or ObjectDisposedException or IOException or InvalidOperationException)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleOpenAsync(HttpContext context)
    {
        var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        string? profileName = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw CliException.Usage("请求体必须是 JSON 对象。");
            }

            if (document.RootElement.TryGetProperty("profile", out var profileElement))
            {
                if (profileElement.ValueKind == JsonValueKind.String)
                {
                    profileName = profileElement.GetString();
                }
                else if (profileElement.ValueKind != JsonValueKind.Null)
                {
                    throw CliException.Usage("profile 必须是字符串。");
                }
            }
        }

        await _opLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            SecsSimSession session;
            try
            {
                session = await _simulator.OpenSessionAsync(profileName, _lifetime.Token).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                throw new CliException("profile_not_found", ex.Message, 3);
            }
            catch (InvalidOperationException ex)
            {
                throw new CliException("profile_required", ex.Message, 2);
            }

            var profile = ResolveProfile(session.ProfileName);
            await WriteSuccessAsync(context, 200, ConfigView.ToSessionInfo(session, profile)).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task HandleSessionRouteAsync(HttpContext context, string remainder)
    {
        var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > 2)
        {
            await WriteErrorAsync(context, new CliException("not_found", "未找到会话接口。", 3)).ConfigureAwait(false);
            return;
        }

        var sessionId = Uri.UnescapeDataString(segments[0]);
        if (segments.Length == 1 && context.Request.Method == "GET")
        {
            var session = FindSession(sessionId);
            await WriteSuccessAsync(
                context,
                200,
                ConfigView.ToSessionInfo(session, ResolveProfile(session.ProfileName))).ConfigureAwait(false);
            return;
        }

        if (segments.Length == 2 && segments[1] == "send" && context.Request.Method == "POST")
        {
            await HandleSendAsync(context, sessionId).ConfigureAwait(false);
            return;
        }

        if (segments.Length == 2 && segments[1] == "close" && context.Request.Method == "POST")
        {
            await HandleCloseAsync(context, sessionId).ConfigureAwait(false);
            return;
        }

        await WriteErrorAsync(context, new CliException("not_found", "未找到会话接口。", 3)).ConfigureAwait(false);
    }

    private async Task HandleSendAsync(HttpContext context, string sessionId)
    {
        var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw CliException.Usage("send 需要请求体 {\"name\":\"...\"}。");
        }

        string? name;
        using (var document = JsonDocument.Parse(body))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(nameElement.GetString()))
            {
                throw CliException.Usage("send 请求体必须包含非空字符串 name。");
            }

            name = nameElement.GetString();
        }

        await _opLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            var session = FindSession(sessionId);
            SendResult result;
            try
            {
                result = await session.SendAsync(name!, _lifetime.Token).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                throw new CliException("send_not_found", ex.Message, 3);
            }

            await WriteSuccessAsync(
                context,
                200,
                new SendResponse(sessionId, name!, result.Status.ToString(), result.SystemBytes)).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task HandleCloseAsync(HttpContext context, string sessionId)
    {
        await _opLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            try
            {
                await _simulator.CloseSessionAsync(sessionId, _lifetime.Token).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                throw new CliException("session_not_found", ex.Message, 3);
            }

            await WriteSuccessAsync(context, 200, new CloseResponse(sessionId, true)).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task HandleLogsAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var filter = BuildFilter(query);
        var limit = ParseInt(QueryValue(query, "limit"), "limit", DefaultLogLimit, 1, MaxLogLimit);
        var offset = ParseInt(QueryValue(query, "offset"), "offset", 0, 0, int.MaxValue);

        await _simulator.FlushAsync(_lifetime.Token).ConfigureAwait(false);
        var entries = await SecsSimLogReader.ReadAsync(_logPath, filter, _lifetime.Token).ConfigureAwait(false);
        var nextLine = await CountPhysicalLinesAsync(_logPath, _lifetime.Token).ConfigureAwait(false);
        var page = entries.Skip(offset).Take(limit).Select(entry => entry.Json).ToList();
        await WriteSuccessAsync(
            context,
            200,
            new LogsResponse(entries.Count, offset, limit, nextLine, page)).ConfigureAwait(false);
    }

    private async Task HandleLogStreamAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var filter = BuildFilter(query);
        var afterLine = ParseInt(QueryValue(query, "afterLine"), "afterLine", -1, -1, int.MaxValue);

        await _simulator.FlushAsync(_lifetime.Token).ConfigureAwait(false);
        var skipUntil = afterLine >= 0
            ? afterLine
            : await CountPhysicalLinesAsync(_logPath, _lifetime.Token).ConfigureAwait(false);

        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, context.RequestAborted);
        var token = linked.Token;
        var output = response.Body;
        var pending = new List<byte>(4096);
        long lastLine = 0;
        long position = 0;
        var lastWrite = Environment.TickCount64;
        try
        {
            await WriteSseAsync(output, "retry: 1000\n\n", token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                await _simulator.FlushAsync(token).ConfigureAwait(false);
                if (File.Exists(_logPath))
                {
                    await using var stream = new FileStream(
                        _logPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        8192,
                        useAsync: true);
                    if (stream.Length < position)
                    {
                        position = 0;
                        pending.Clear();
                        lastLine = 0;
                        skipUntil = 0;
                    }

                    stream.Seek(position, SeekOrigin.Begin);
                    var buffer = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        position += read;
                        for (var i = 0; i < read; i++)
                        {
                            pending.Add(buffer[i]);
                        }

                        while (true)
                        {
                            var newlineIndex = pending.IndexOf((byte)'\n');
                            if (newlineIndex < 0)
                            {
                                break;
                            }

                            var lineBytes = pending.GetRange(0, newlineIndex).ToArray();
                            pending.RemoveRange(0, newlineIndex + 1);
                            lastLine++;
                            if (lastLine <= skipUntil)
                            {
                                continue;
                            }

                            var line = Encoding.UTF8.GetString(lineBytes).TrimEnd('\r');
                            if (string.IsNullOrWhiteSpace(line))
                            {
                                continue;
                            }

                            JsonDocument document;
                            try
                            {
                                document = JsonDocument.Parse(line);
                            }
                            catch (JsonException)
                            {
                                continue;
                            }

                            using (document)
                            {
                                if (!LogFilterMatch.Matches(document.RootElement, filter))
                                {
                                    continue;
                                }
                            }

                            await WriteSseAsync(output, $"data: {line}\n\n", token).ConfigureAwait(false);
                            lastWrite = Environment.TickCount64;
                        }
                    }
                }

                if (Environment.TickCount64 - lastWrite >= 5000)
                {
                    await WriteSseAsync(output, ": ping\n\n", token).ConfigureAwait(false);
                    lastWrite = Environment.TickCount64;
                }

                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private async Task HandleShutdownAsync(HttpContext context)
    {
        await _opLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            await WriteSuccessAsync(context, 200, new ShutdownResponse(true, _instance)).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }

        _shutdownRequested.TrySetResult();
        _ = DisposeAsync();
    }

    private async Task ServeStaticAsync(HttpContext context, string path)
    {
        if (context.Request.Method != "GET")
        {
            context.Response.StatusCode = 405;
            return;
        }

        var (fileName, contentType) = path switch
        {
            "/" or "/index.html" => ("index.html", "text/html; charset=utf-8"),
            "/app.js" => ("app.js", "text/javascript; charset=utf-8"),
            "/style.css" => ("style.css", "text/css; charset=utf-8"),
            _ => (string.Empty, string.Empty),
        };

        if (fileName.Length == 0)
        {
            context.Response.StatusCode = 404;
            return;
        }

        var bytes = await ReadUiBytesAsync(fileName).ConfigureAwait(false);
        if (bytes is null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = contentType;
        context.Response.ContentLength = bytes.Length;
        context.Response.Headers["Cache-Control"] = "no-store";
        await context.Response.Body.WriteAsync(bytes, _lifetime.Token).ConfigureAwait(false);
    }

    private async Task<byte[]?> ReadUiBytesAsync(string fileName)
    {
        if (_uiDirectory is not null)
        {
            var file = Path.Combine(_uiDirectory, fileName);
            return File.Exists(file)
                ? await File.ReadAllBytesAsync(file, _lifetime.Token).ConfigureAwait(false)
                : null;
        }

        var resourceName = "OpenCIM.SimUi." + fileName;
        await using var stream = typeof(HostServer).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, _lifetime.Token).ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request)
    {
        if (request.ContentLength > 1024 * 1024)
        {
            throw CliException.Usage("请求体过大。");
        }

        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static SecsSimLogFilter BuildFilter(IQueryCollection query)
    {
        var stream = ParseOptionalInt(QueryValue(query, "stream"), "stream", 0, 127);
        var function = ParseOptionalInt(QueryValue(query, "function"), "function", 0, 255);
        return new SecsSimLogFilter
        {
            Kind = NullIfEmpty(QueryValue(query, "kind")),
            SessionId = NullIfEmpty(QueryValue(query, "sessionId")),
            Stream = stream,
            Function = function,
            Event = NullIfEmpty(QueryValue(query, "event")),
        };
    }

    private static string? QueryValue(IQueryCollection query, string name)
        => query.TryGetValue(name, out var value) ? value.ToString() : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static int? ParseOptionalInt(string? value, string name, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!int.TryParse(value, out var parsed) || parsed < min || parsed > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return parsed;
    }

    private static int ParseInt(string? value, string name, int defaultValue, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value, out var parsed) || parsed < min || parsed > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return parsed;
    }

    private static async Task WriteSseAsync(Stream output, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> CountPhysicalLinesAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        var count = 0;
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            8192,
            useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            count++;
        }

        return count;
    }

    private SecsSimProfile ResolveProfile(string profileName)
        => _simulator.Config.Profiles.First(profile => string.Equals(profile.Name, profileName, StringComparison.Ordinal));

    private SecsSimSession FindSession(string sessionId)
    {
        var session = _simulator.Sessions.FirstOrDefault(candidate => string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal));
        return session ?? throw new CliException("session_not_found", $"未找到会话 '{sessionId}'。", 3);
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var supplied = header["Bearer ".Length..].Trim();
        var expected = _token;
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes);
    }

    private static async Task WriteSuccessAsync(HttpContext context, int statusCode, object data)
    {
        await WriteJsonAsync(context, statusCode, CliJson.SerializeSuccess(data)).ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(HttpContext context, CliException error)
    {
        var statusCode = error.Code switch
        {
            "usage_error" or "config_invalid" or "config_not_found" or "profile_required" => 400,
            "profile_not_found" or "session_not_found" or "send_not_found" or "not_found" => 404,
            "unauthorized" => 401,
            "timeout" => 408,
            "already_started" => 409,
            _ => 500,
        };
        var json = CliJson.SerializeError(error.ToApiError());
        await WriteJsonAsync(context, statusCode, json).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpContext context, int statusCode, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var response = context.Response;
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.Body.WriteAsync(bytes).ConfigureAwait(false);
    }
}
