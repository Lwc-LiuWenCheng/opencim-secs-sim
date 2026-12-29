using System.Globalization;
using OpenCim.Secs.Connector;

namespace OpenCim.Secs.Simulator;

/// <summary>模拟器运行时可注入项；默认使用真实 Socket 传输和系统时钟。</summary>
public sealed class SecsSimulatorOptions
{
    public string? LogPath { get; init; }

    public IConnectorTransport? Transport { get; init; }

    public IDeviceResolver? DeviceResolver { get; init; }

    public TimeProvider? Clock { get; init; }
}

/// <summary>独立 SECS 会话模拟器入口：打开会话、收/发消息、写 JSONL 日志。</summary>
public sealed class SecsSimulator : IAsyncDisposable
{
    private readonly List<SecsSimSession> _sessions = [];
    private readonly SecsSimLogWriter _log;
    private readonly SecsSimulatorOptions _options;
    private readonly object _gate = new();
    private int _nextSessionId;
    private int _disposed;

    public SecsSimulator(SecsSimConfig config, SecsSimulatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        Config = config;
        _options = options ?? new SecsSimulatorOptions();
        var clock = _options.Clock ?? TimeProvider.System;
        var path = _options.LogPath ?? DefaultLogPath(clock);
        _log = new SecsSimLogWriter(path, clock);
    }

    public SecsSimConfig Config { get; }

    public string LogPath => _log.Path;

    public IReadOnlyList<SecsSimSession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return [.. _sessions];
            }
        }
    }

    public static async Task<SecsSimulator> CreateAsync(
        string configPath,
        SecsSimulatorOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var config = await SecsSimConfigLoader.LoadFileAsync(configPath, cancellationToken).ConfigureAwait(false);
        return new SecsSimulator(config, options);
    }

    public async Task<SecsSimSession> OpenSessionAsync(
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var profile = Config.ResolveProfile(profileName);
        var sessionId = "S" + Interlocked.Increment(ref _nextSessionId).ToString("D4", CultureInfo.InvariantCulture);
        var session = new SecsSimSession(sessionId, profile, _log, _options);
        _log.WriteSession(sessionId, "open", writer =>
        {
            writer.WriteString("profile", profile.Name);
            writer.WriteString("role", profile.Role == ConnectorRole.Active ? "active" : "passive");
            if (profile.Role == ConnectorRole.Passive)
            {
                writer.WriteString("local", $"{profile.ListenHost}:{profile.ListenPort}");
            }
            else
            {
                writer.WriteString("remote", $"{profile.RemoteHost}:{profile.RemotePort}");
            }
        });

        try
        {
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        lock (_gate)
        {
            _sessions.Add(session);
        }

        return session;
    }

    public async Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        SecsSimSession? session;
        lock (_gate)
        {
            session = _sessions.Find(candidate => string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal));
        }

        if (session is null)
        {
            throw new KeyNotFoundException($"未找到会话 '{sessionId}'。");
        }

        await session.CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task FlushAsync(CancellationToken cancellationToken = default) => _log.FlushAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SecsSimSession[] sessions;
        lock (_gate)
        {
            sessions = [.. _sessions];
        }

        foreach (var session in sessions)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        await _log.FlushAsync().ConfigureAwait(false);
        await _log.DisposeAsync().ConfigureAwait(false);
    }

    private static string DefaultLogPath(TimeProvider clock)
        => Path.Combine(
            "logs",
            $"secs-sim-{clock.GetLocalNow().ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}.jsonl");
}
