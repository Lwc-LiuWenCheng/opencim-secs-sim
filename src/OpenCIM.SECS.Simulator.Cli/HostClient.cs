using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli;

internal sealed record CloseResponse(string SessionId, bool Closed);

internal sealed record FlushResponse(bool Flushed);

internal sealed record ShutdownResponse(bool Stopped, string Instance);

internal sealed class HostClient : IDisposable
{
    private readonly HttpClient _http;

    private HostClient(HostMetadata metadata)
    {
        Metadata = metadata;
        _http = new HttpClient
        {
            BaseAddress = new Uri(metadata.Url),
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", metadata.Token);
    }

    public HostMetadata Metadata { get; }

    public static HostClient Connect(string instance, bool cleanupStale = true)
    {
        RuntimeStore.ValidateInstance(instance);
        var metadata = RuntimeStore.ReadLiveMetadata(instance, cleanupStale)
            ?? throw new CliException("not_started", $"实例 '{instance}' 未运行。先执行 secssim start --config <配置文件>。", 4);
        return new HostClient(metadata);
    }

    public async Task<HostStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Get, "api/status", null, cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<HostStatus>(data.GetRawText())
            ?? throw new CliException("internal_error", "宿主返回了空的 status。", 1);
    }

    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Get, "api/sessions", null, cancellationToken).ConfigureAwait(false);
        if (!data.TryGetProperty("sessions", out var sessions))
        {
            return [];
        }

        return CliJson.Deserialize<List<SessionInfo>>(sessions.GetRawText()) ?? [];
    }

    public async Task<SessionInfo> OpenSessionAsync(string? profile, CancellationToken cancellationToken = default)
    {
        var body = CliJson.Serialize(new ProfileRequest(profile));
        var data = await RequestAsync(HttpMethod.Post, "api/sessions", body, cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<SessionInfo>(data.GetRawText())
            ?? throw new CliException("internal_error", "宿主返回了空的会话信息。", 1);
    }

    public async Task<SessionInfo> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Get,
            "api/sessions/" + Uri.EscapeDataString(sessionId),
            null,
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<SessionInfo>(data.GetRawText())
            ?? throw new CliException("internal_error", "宿主返回了空的会话信息。", 1);
    }

    public async Task<SendResponse> SendAsync(string sessionId, string name, CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Post,
            "api/sessions/" + Uri.EscapeDataString(sessionId) + "/send",
            CliJson.Serialize(new SendRequest(name)),
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<SendResponse>(data.GetRawText())
            ?? throw new CliException("internal_error", "宿主返回了空的发送结果。", 1);
    }

    public async Task<CloseResponse> CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Post,
            "api/sessions/" + Uri.EscapeDataString(sessionId) + "/close",
            "{}",
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<CloseResponse>(data.GetRawText())
            ?? new CloseResponse(sessionId, true);
    }

    public async Task<FlushResponse> FlushAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Post, "api/flush", "{}", cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<FlushResponse>(data.GetRawText()) ?? new FlushResponse(true);
    }

    public async Task<LogsResponse> ReadLogsAsync(
        SecsSimLogFilter filter,
        int limit,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (filter.Kind is not null)
        {
            query.Add("kind=" + Uri.EscapeDataString(filter.Kind));
        }

        if (filter.SessionId is not null)
        {
            query.Add("sessionId=" + Uri.EscapeDataString(filter.SessionId));
        }

        if (filter.Stream is not null)
        {
            query.Add("stream=" + filter.Stream.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (filter.Function is not null)
        {
            query.Add("function=" + filter.Function.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (filter.Event is not null)
        {
            query.Add("event=" + Uri.EscapeDataString(filter.Event));
        }

        query.Add("limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        query.Add("offset=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var data = await RequestAsync(
            HttpMethod.Get,
            "api/logs?" + string.Join('&', query),
            null,
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<LogsResponse>(data.GetRawText())
            ?? throw new CliException("internal_error", "宿主返回了空的日志结果。", 1);
    }

    public async Task<ShutdownResponse> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Post, "api/shutdown", "{}", cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<ShutdownResponse>(data.GetRawText()) ?? new ShutdownResponse(true, Metadata.Instance);
    }

    public void Dispose() => _http.Dispose();

    private async Task<JsonElement> RequestAsync(
        HttpMethod method,
        string path,
        string? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new CliException("daemon_unavailable", $"无法连接宿主 {Metadata.Url}：{ex.Message}", 4);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CliException("timeout", $"请求宿主超时：{ex.Message}", 4);
        }

        using (response)
        {
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new CliException("daemon_unavailable", $"读取宿主响应失败：{ex.Message}", 4);
            }

            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(text);
                root = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new CliException(
                    "daemon_unavailable",
                    $"宿主响应不是合法 JSON（HTTP {(int)response.StatusCode}）：{ex.Message}",
                    4);
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("ok", out var ok)
                && ok.ValueKind == JsonValueKind.True
                && root.TryGetProperty("data", out var data))
            {
                return data;
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind == JsonValueKind.Object)
            {
                var error = CliJson.Deserialize<ApiError>(errorElement.GetRawText());
                if (error is not null)
                {
                    throw CliException.FromApi(error);
                }
            }

            throw new CliException(
                "daemon_unavailable",
                $"宿主返回了无法识别的响应（HTTP {(int)response.StatusCode}）。",
                4);
        }
    }
}
