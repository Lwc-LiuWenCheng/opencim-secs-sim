using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using OpenCim.Secs.Contracts;

namespace OpenCim.Secs.Simulator;

internal readonly record struct SecsSimMessageHeader(
    ushort DeviceId,
    byte Stream,
    byte Function,
    bool W,
    uint SystemBytes);

/// <summary>日志过滤条件；未设置的字段不参与过滤。</summary>
public sealed class SecsSimLogFilter
{
    public string? Kind { get; init; }

    public string? SessionId { get; init; }

    public int? Stream { get; init; }

    public int? Function { get; init; }

    public string? Event { get; init; }

    internal bool Matches(string kind, string? sessionId, int? stream, int? function, string? eventName)
    {
        if (Kind is not null && !string.Equals(Kind, kind, StringComparison.Ordinal))
        {
            return false;
        }

        if (SessionId is not null && !string.Equals(SessionId, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (Stream is not null && Stream != stream)
        {
            return false;
        }

        if (Function is not null && Function != function)
        {
            return false;
        }

        if (Event is not null && !string.Equals(Event, eventName, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}

public sealed class SecsSimLogEntry
{
    public required string Kind { get; init; }

    public string? SessionId { get; init; }

    public int? Stream { get; init; }

    public int? Function { get; init; }

    public string? Event { get; init; }

    public required JsonElement Json { get; init; }
}

/// <summary>读取 JSONL 日志并按 kind / sessionId / SxFy / event 过滤。</summary>
public static class SecsSimLogReader
{
    public static async Task<IReadOnlyList<SecsSimLogEntry>> ReadAsync(
        string path,
        SecsSimLogFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var entries = new List<SecsSimLogEntry>();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var kind = root.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
                ? kindElement.GetString()!
                : string.Empty;
            var sessionId = root.TryGetProperty("sessionId", out var sessionElement) && sessionElement.ValueKind == JsonValueKind.String
                ? sessionElement.GetString()
                : null;
            var eventName = root.TryGetProperty("event", out var eventElement) && eventElement.ValueKind == JsonValueKind.String
                ? eventElement.GetString()
                : null;

            int? streamNumber = null;
            int? functionNumber = null;
            if (root.TryGetProperty("header", out var headerElement) && headerElement.ValueKind == JsonValueKind.Object)
            {
                if (headerElement.TryGetProperty("stream", out var streamElement) && streamElement.TryGetInt32(out var streamValue))
                {
                    streamNumber = streamValue;
                }

                if (headerElement.TryGetProperty("function", out var functionElement) && functionElement.TryGetInt32(out var functionValue))
                {
                    functionNumber = functionValue;
                }
            }

            if (filter is not null && !filter.Matches(kind, sessionId, streamNumber, functionNumber, eventName))
            {
                continue;
            }

            entries.Add(new SecsSimLogEntry
            {
                Kind = kind,
                SessionId = sessionId,
                Stream = streamNumber,
                Function = functionNumber,
                Event = eventName,
                Json = root.Clone(),
            });
        }

        return entries;
    }
}

internal sealed class SecsSimLogWriter : IAsyncDisposable
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private readonly Channel<LogCommand> _channel = Channel.CreateUnbounded<LogCommand>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly StreamWriter _stream;
    private readonly Task _writerTask;
    private readonly TimeProvider _clock;
    private readonly string _startedAt;
    private int _disposed;

    public SecsSimLogWriter(string path, TimeProvider clock)
    {
        _clock = clock;
        Path = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _stream = new StreamWriter(
            new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Read, 8192, useAsync: true),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        _startedAt = FormatTimestamp(clock.GetLocalNow());
        _writerTask = Task.Run(WriteLoopAsync);
        Write("meta", null, writer =>
        {
            writer.WriteString("format", "secs-sim-log");
            writer.WriteNumber("version", 1);
            writer.WriteString("startedAt", _startedAt);
        });
    }

    public string Path { get; }

    public void WriteSession(string sessionId, string eventName, Action<Utf8JsonWriter>? fields = null)
    {
        Write("session", sessionId, writer =>
        {
            writer.WriteString("event", eventName);
            fields?.Invoke(writer);
        });
    }

    public void WriteMessage(
        string kind,
        string sessionId,
        SecsSimMessageHeader header,
        SecsItem? body,
        string? source = null)
    {
        Write(kind, sessionId, writer =>
        {
            WriteHeader(writer, header);
            writer.WritePropertyName("body");
            if (body is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                SecsSimItemJson.Write(writer, body);
            }

            if (source is not null)
            {
                writer.WriteString("source", source);
            }
        });
    }

    public void WriteError(
        string sessionId,
        string code,
        string message,
        SecsSimMessageHeader? header = null,
        string? rawHex = null,
        SecsItem? body = null)
    {
        Write("error", sessionId, writer =>
        {
            writer.WriteString("code", code);
            writer.WriteString("message", message);
            if (header.HasValue)
            {
                WriteHeader(writer, header.Value);
            }

            if (rawHex is not null)
            {
                writer.WriteString("rawHex", rawHex);
            }

            if (body is not null)
            {
                writer.WritePropertyName("body");
                SecsSimItemJson.Write(writer, body);
            }
        });
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite(new LogCommand(null, completion)))
        {
            return;
        }

        await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _writerTask.ConfigureAwait(false);
        }
        finally
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Write(string kind, string? sessionId, Action<Utf8JsonWriter>? fields)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var line = Serialize(kind, sessionId, fields);
        _channel.Writer.TryWrite(new LogCommand(line, null));
    }

    private string Serialize(string kind, string? sessionId, Action<Utf8JsonWriter>? fields)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", FormatTimestamp(_clock.GetLocalNow()));
            writer.WriteString("kind", kind);
            if (sessionId is not null)
            {
                writer.WriteString("sessionId", sessionId);
            }

            fields?.Invoke(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteHeader(Utf8JsonWriter writer, SecsSimMessageHeader header)
    {
        writer.WritePropertyName("header");
        writer.WriteStartObject();
        writer.WriteNumber("deviceId", header.DeviceId);
        writer.WriteNumber("stream", header.Stream);
        writer.WriteNumber("function", header.Function);
        writer.WriteBoolean("w", header.W);
        writer.WriteNumber("systemBytes", header.SystemBytes);
        writer.WriteEndObject();
    }

    private static string FormatTimestamp(DateTimeOffset timestamp)
        => timestamp.ToString("O", CultureInfo.InvariantCulture);

    private async Task WriteLoopAsync()
    {
        await foreach (var command in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (command.Line is not null)
            {
                await _stream.WriteLineAsync(command.Line).ConfigureAwait(false);
            }

            if (command.Flush is not null)
            {
                await _stream.FlushAsync().ConfigureAwait(false);
                command.Flush.TrySetResult(true);
            }
        }

        await _stream.FlushAsync().ConfigureAwait(false);
    }

    private readonly record struct LogCommand(string? Line, TaskCompletionSource<bool>? Flush);
}
