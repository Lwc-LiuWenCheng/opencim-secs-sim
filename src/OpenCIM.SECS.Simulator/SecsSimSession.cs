using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using OpenCim.Secs.Connector;
using OpenCim.Secs.Contracts;
using OpenCim.Secs.Parser;

namespace OpenCim.Secs.Simulator;

/// <summary>一个已 Open 的 SECS/HSMS 会话；所有消息日志绑定自己的 SessionId。</summary>
public sealed class SecsSimSession : IConnectorEventSink, IConnectorFrameSink, IAsyncDisposable
{
    private readonly string _sessionId;
    private readonly SecsSimProfile _profile;
    private readonly SecsSimLogWriter _log;
    private readonly HsmsStandaloneConnector _connector;
    private readonly Dictionary<(byte Stream, byte Function), SecsSimReply> _replies;
    private readonly Dictionary<string, SecsSimSend> _sends;
    private readonly Channel<InboundData> _inbound = Channel.CreateUnbounded<InboundData>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cts = new();
    private Task? _processTask;
    private long? _connectionId;
    private int _selectedSessionId = -1;
    private int _started;
    private int _closed;
    private int _closedLogged;

    internal SecsSimSession(
        string sessionId,
        SecsSimProfile profile,
        SecsSimLogWriter log,
        SecsSimulatorOptions options)
    {
        _sessionId = sessionId;
        _profile = profile;
        _log = log;
        _replies = new Dictionary<(byte, byte), SecsSimReply>();
        foreach (var reply in profile.Replies)
        {
            _replies[(reply.Stream, reply.Function)] = reply;
        }

        _sends = new Dictionary<string, SecsSimSend>(StringComparer.Ordinal);
        foreach (var send in profile.Sends)
        {
            _sends.Add(send.Name, send);
        }

        _connector = new HsmsStandaloneConnector(CreateConnectorOptions(profile, this, options));
    }

    public string SessionId => _sessionId;

    public string ProfileName => _profile.Name;

    public HsmsState ConnectionState => _connector.State;

    public async Task<SendResult> SendAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!_sends.TryGetValue(name, out var send))
        {
            throw new KeyNotFoundException($"未找到发送项 '{name}'。");
        }

        return await SendCoreAsync(send.Stream, send.Function, send.W, send.Body, null, "manual", cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _connector.Close();
        }
        catch (ObjectDisposedException)
        {
            // 已关闭路径，幂等处理。
        }

        _inbound.Writer.TryComplete();
        if (_processTask is not null)
        {
            try
            {
                await _processTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _cts.Cancel();
            }
        }

        try
        {
            await _connector.DisposeAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Dispose 后再次 Dispose 不会发生；保持幂等。
        }

        LogClosed("ClosedByRequest", null, null, _connectionId);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    void IConnectorEventSink.OnEvent(in ConnectorEvent connectorEvent)
    {
        var evt = connectorEvent;
        switch (evt.EventType)
        {
            case ConnectorEventType.TcpConnected:
                _connectionId = evt.ConnId;
                _log.WriteSession(SessionId, "connected", writer =>
                {
                    writer.WriteNumber("connectionId", evt.ConnId);
                    writer.WriteString("remote", evt.Remote);
                });
                break;
            case ConnectorEventType.HsmsSelected:
                Volatile.Write(ref _selectedSessionId, evt.SessionId);
                _log.WriteSession(SessionId, "selected", writer =>
                {
                    writer.WriteNumber("connectionId", evt.ConnId);
                    writer.WriteString("remote", evt.Remote);
                    writer.WriteNumber("session", evt.SessionId);
                });
                break;
            case ConnectorEventType.HsmsDeselected:
                _log.WriteSession(SessionId, "deselected", writer =>
                {
                    writer.WriteNumber("connectionId", evt.ConnId);
                    writer.WriteString("reason", evt.Reason.ToString());
                    writer.WriteNumber("durationMs", (long)evt.Duration.TotalMilliseconds);
                });
                break;
            case ConnectorEventType.TcpDisconnected:
                _inbound.Writer.TryComplete();
                LogClosed(
                    evt.Reason.ToString(),
                    evt.Duration,
                    evt.Remote,
                    evt.ConnId);
                break;
        }
    }

    bool IConnectorFrameSink.OnFrame(in InboundFrame frame)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return true;
        }

        var body = frame.Body.IsEmpty
            ? Array.Empty<byte>()
            : System.Buffers.BuffersExtensions.ToArray(frame.Body);
        _ = _inbound.Writer.TryWrite(new InboundData(frame.Header, body));
        return true;
    }

    internal async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("会话已经启动。");
        }

        _processTask = Task.Run(() => ProcessInboundAsync(_cts.Token), CancellationToken.None);
        try
        {
            await _connector.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.WriteError(SessionId, "connect_failed", ex.Message);
            throw;
        }
    }

    private async Task ProcessInboundAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var inbound in _inbound.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await HandleInboundAsync(inbound, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.WriteError(SessionId, "session_error", ex.Message, ToLogHeader(inbound.Header));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task HandleInboundAsync(InboundData inbound, CancellationToken cancellationToken)
    {
        var header = inbound.Header;
        var logHeader = ToLogHeader(header);
        SecsItem? body = null;
        if (inbound.Body.Length > 0)
        {
            try
            {
                body = E5ItemCodec.Decode(inbound.Body);
            }
            catch (E5CodecException ex)
            {
                _log.WriteError(
                    SessionId,
                    "decode_failed",
                    $"E5 item 解码失败：{ex.Message}",
                    logHeader,
                    Convert.ToHexString(inbound.Body));
                return;
            }
        }

        _log.WriteMessage("rx", SessionId, logHeader, body);

        if (!header.IsPrimary || !header.WBit)
        {
            return;
        }

        if (!_replies.TryGetValue((header.Stream, header.Function), out var reply))
        {
            return;
        }

        var responseFunction = (byte)(header.Function + 1);
        await SendCoreAsync(
            header.Stream,
            responseFunction,
            false,
            reply.Body,
            header.SystemBytes,
            "reply",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<SendResult> SendCoreAsync(
        byte stream,
        byte function,
        bool w,
        SecsItem? body,
        uint? systemBytes,
        string source,
        CancellationToken cancellationToken)
    {
        byte[] encoded;
        try
        {
            encoded = body is null ? [] : E5ItemCodec.Encode(body);
        }
        catch (Exception ex) when (ex is E5CodecException or SecsValidationException)
        {
            var failedHeader = new SecsSimMessageHeader(LogDeviceId, stream, function, w, systemBytes ?? 0);
            _log.WriteError(SessionId, "encode_failed", ex.Message, failedHeader, null, body);
            return new SendResult(SendStatus.InvalidRequest, systemBytes ?? 0);
        }

        var result = await _connector.SendAsync(stream, function, w, encoded, systemBytes, cancellationToken)
            .ConfigureAwait(false);
        var txHeader = new SecsSimMessageHeader(LogDeviceId, stream, function, w, result.SystemBytes);
        if (result.Status == SendStatus.Queued)
        {
            _log.WriteMessage("tx", SessionId, txHeader, body, source);
        }
        else
        {
            _log.WriteError(SessionId, "send_failed", $"发送未入队：{result.Status}", txHeader, null, body);
        }

        return result;
    }

    private void LogClosed(string reason, TimeSpan? duration, string? remote, long? connectionId)
    {
        if (Interlocked.Exchange(ref _closedLogged, 1) != 0)
        {
            return;
        }

        _log.WriteSession(SessionId, "closed", writer =>
        {
            if (connectionId.HasValue)
            {
                writer.WriteNumber("connectionId", connectionId.Value);
            }

            writer.WriteString("reason", reason);
            if (duration.HasValue)
            {
                writer.WriteNumber("durationMs", (long)duration.Value.TotalMilliseconds);
            }

            if (remote is not null)
            {
                writer.WriteString("remote", remote);
            }
        });
    }

    private static SecsSimMessageHeader ToLogHeader(HsmsHeader header)
        => new(header.SessionId, header.Stream, header.Function, header.WBit, header.SystemBytes);

    private ushort LogDeviceId
    {
        get
        {
            var selected = Volatile.Read(ref _selectedSessionId);
            return selected >= 0 ? (ushort)selected : _profile.DeviceId;
        }
    }

    private static StandaloneConnectorOptions CreateConnectorOptions(
        SecsSimProfile profile,
        IConnectorEventSink eventSink,
        SecsSimulatorOptions options)
    {
        EndPoint? local = null;
        EndPoint? remote = null;
        ushort? deviceId = null;
        if (profile.Role == ConnectorRole.Active)
        {
            remote = new IPEndPoint(ResolveAddress(profile.RemoteHost!), profile.RemotePort!.Value);
            deviceId = profile.DeviceId;
        }
        else
        {
            local = new IPEndPoint(
                ResolveAddress(profile.ListenHost ?? "127.0.0.1"),
                profile.ListenPort!.Value);
        }

        return new StandaloneConnectorOptions
        {
            Role = profile.Role,
            RemoteEndPoint = remote,
            LocalEndPoint = local,
            DeviceId = deviceId,
            Transport = options.Transport,
            DeviceResolver = options.DeviceResolver,
            EventSink = eventSink,
            FrameSink = (IConnectorFrameSink)eventSink,
            Clock = options.Clock,
        };
    }

    private static IPAddress ResolveAddress(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return address;
        }

        var addresses = Dns.GetHostAddresses(host);
        foreach (var candidate in addresses)
        {
            if (candidate.AddressFamily == AddressFamily.InterNetwork)
            {
                return candidate;
            }
        }

        return addresses.Length > 0
            ? addresses[0]
            : throw new InvalidOperationException($"无法解析主机 '{host}'。");
    }

    private readonly record struct InboundData(HsmsHeader Header, byte[] Body);
}
