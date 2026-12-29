using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli.Tests;

public sealed class UiAndSseTests
{
    [Fact]
    public async Task HostServesStaticUiFiles()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var configPath = temp.File("config.json");
        await File.WriteAllTextAsync(configPath, TestPorts.ExampleConfig(TestPorts.Free()));
        var instance = "ui-" + Guid.NewGuid().ToString("N")[..8];
        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, configPath, temp.File("log.jsonl"), Port: 0));
        var metadata = RuntimeStore.ReadMetadata(instance)!;
        using var http = new HttpClient { BaseAddress = new Uri(metadata.Url) };

        using var index = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Equal("text/html", index.Content.Headers.ContentType?.MediaType);
        var html = await index.Content.ReadAsStringAsync();
        Assert.Contains("SECS-SIM", html, StringComparison.Ordinal);
        Assert.Contains("/app.js", html, StringComparison.Ordinal);

        using var script = await http.GetAsync("/app.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        var js = await script.Content.ReadAsStringAsync();
        Assert.Contains("/api/logs/stream", js, StringComparison.Ordinal);
        Assert.Contains("Authorization", js, StringComparison.Ordinal);

        using var style = await http.GetAsync("/style.css");
        Assert.Equal(HttpStatusCode.OK, style.StatusCode);
        Assert.Equal("text/css", style.Content.Headers.ContentType?.MediaType);

        using var missing = await http.GetAsync("/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await server.StopAsync();
    }

    [Fact]
    public async Task LogStreamPushesNewMatchingEntries()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var configPath = temp.File("config.json");
        await File.WriteAllTextAsync(configPath, TestPorts.ExampleConfig(TestPorts.Free()));
        var instance = "sse-" + Guid.NewGuid().ToString("N")[..8];
        var logPath = temp.File("log.jsonl");
        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, configPath, logPath, Port: 0));
        using var client = HostClient.Connect(instance);
        var eqp = await client.OpenSessionAsync("eqp");
        var host = await client.OpenSessionAsync("host");
        await Wait.UntilAsync(
            async () =>
            {
                var eqpState = await client.GetSessionAsync(eqp.SessionId);
                var hostState = await client.GetSessionAsync(host.SessionId);
                return eqpState.State == "Selected" && hostState.State == "Selected";
            },
            "sessions did not become Selected");

        var snapshot = await client.ReadLogsAsync(new SecsSimLogFilter(), limit: 500, offset: 0);
        var metadata = RuntimeStore.ReadMetadata(instance)!;
        using var http = new HttpClient { BaseAddress = new Uri(metadata.Url), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", metadata.Token);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var url = $"api/logs/stream?afterLine={snapshot.NextLine}&kind=tx&sessionId={Uri.EscapeDataString(eqp.SessionId)}";
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var send = await client.SendAsync(host.SessionId, "AreYouThere");
        Assert.Equal("Queued", send.Status);

        JsonElement? reply = null;
        while (!cts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line["data:".Length..].Trim());
            var root = document.RootElement;
            if (root.TryGetProperty("source", out var source)
                && source.GetString() == "reply"
                && root.GetProperty("header").GetProperty("stream").GetInt32() == 1
                && root.GetProperty("header").GetProperty("function").GetInt32() == 2)
            {
                reply = root.Clone();
                break;
            }
        }

        Assert.NotNull(reply);
        Assert.Equal(eqp.SessionId, reply.Value.GetProperty("sessionId").GetString());
        Assert.False(reply.Value.GetProperty("header").GetProperty("w").GetBoolean());

        await client.CloseSessionAsync(eqp.SessionId);
        await client.CloseSessionAsync(host.SessionId);
        await server.StopAsync();
    }
}
