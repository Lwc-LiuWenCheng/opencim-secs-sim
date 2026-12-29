using System.Net;
using System.Net.Http.Headers;
using System.Text;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli.Tests;

public sealed class HostServerTests
{
    [Fact]
    public async Task HostApiDrivesExistingSimulatorFeaturesEndToEnd()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var configPath = temp.File("config.json");
        var logPath = temp.File("log.jsonl");
        await File.WriteAllTextAsync(configPath, TestPorts.ExampleConfig(TestPorts.Free()));
        var instance = "api-" + Guid.NewGuid().ToString("N")[..8];

        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, configPath, logPath, Port: 0));

        using var client = HostClient.Connect(instance);
        var status = await client.GetStatusAsync();
        Assert.Equal(instance, status.Instance);
        Assert.Equal(logPath, status.LogPath);
        Assert.Equal(2, status.Profiles.Count);
        Assert.Empty(status.Sessions);
        Assert.Contains("#token=", status.UiUrl, StringComparison.Ordinal);
        Assert.Equal(1, status.Profiles.Single(p => p.Name == "eqp").Replies.Single().Function);
        Assert.Equal("AreYouThere", status.Profiles.Single(p => p.Name == "host").Sends.Single().Name);

        var eqp = await client.OpenSessionAsync("eqp");
        var host = await client.OpenSessionAsync("host");
        Assert.Equal("eqp", eqp.Profile);
        Assert.Equal("host", host.Profile);
        Assert.NotEqual(eqp.SessionId, host.SessionId);

        await Wait.UntilAsync(
            async () =>
            {
                var eqpState = await client.GetSessionAsync(eqp.SessionId);
                var hostState = await client.GetSessionAsync(host.SessionId);
                return eqpState.State == "Selected" && hostState.State == "Selected";
            },
            "active/passive sessions did not become Selected");

        var send = await client.SendAsync(host.SessionId, "AreYouThere");
        Assert.Equal("Queued", send.Status);
        Assert.NotEqual(0u, send.SystemBytes);

        await Wait.UntilAsync(
            async () =>
            {
                var logs = await client.ReadLogsAsync(
                    new SecsSimLogFilter { SessionId = eqp.SessionId, Kind = "tx" },
                    limit: 50,
                    offset: 0);
                return logs.Entries.Any(entry =>
                    entry.TryGetProperty("source", out var source)
                    && source.GetString() == "reply"
                    && entry.GetProperty("header").GetProperty("stream").GetInt32() == 1
                    && entry.GetProperty("header").GetProperty("function").GetInt32() == 2
                    && entry.GetProperty("header").GetProperty("w").GetBoolean() == false);
            },
            "passive simulator did not log automatic S1F2 reply");

        var all = await client.ReadLogsAsync(new SecsSimLogFilter(), limit: 200, offset: 0);
        Assert.True(all.Total > 0);
        Assert.NotEqual(0, all.NextLine);
        Assert.Equal(all.Total, (await client.ReadLogsAsync(new SecsSimLogFilter(), limit: 5000, offset: 0)).Entries.Count);
        Assert.Throws<CliException>(() => client.ReadLogsAsync(new SecsSimLogFilter(), limit: 0, offset: 0).GetAwaiter().GetResult());

        var error = await Assert.ThrowsAsync<CliException>(() => client.SendAsync(host.SessionId, "Missing"));
        Assert.Equal("send_not_found", error.Code);
        var missingProfile = await Assert.ThrowsAsync<CliException>(() => client.OpenSessionAsync("missing"));
        Assert.Equal("profile_not_found", missingProfile.Code);
        var missingSession = await Assert.ThrowsAsync<CliException>(() => client.GetSessionAsync("S9999"));
        Assert.Equal("session_not_found", missingSession.Code);

        await client.CloseSessionAsync(eqp.SessionId);
        await client.CloseSessionAsync(host.SessionId);
        Assert.DoesNotContain(await client.ListSessionsAsync(), session => session.State != "NotConnected");
        await client.FlushAsync();

        await server.StopAsync();
        Assert.Null(RuntimeStore.ReadMetadata(instance));
        Assert.False(File.Exists(RuntimeStore.MetadataPath(instance)));
    }

    [Fact]
    public async Task UnauthorizedAndInvalidConfigFailWithStructuredErrors()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var instance = "auth-" + Guid.NewGuid().ToString("N")[..8];
        var configPath = temp.File("config.json");
        await File.WriteAllTextAsync(configPath, TestPorts.ExampleConfig(TestPorts.Free()));
        var logPath = temp.File("log.jsonl");

        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, configPath, logPath, Port: 0));
        var metadata = RuntimeStore.ReadMetadata(instance)!;
        using var http = new HttpClient { BaseAddress = new Uri(metadata.Url) };
        using var response = await http.GetAsync("api/status");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var unauthorized = JsonAssert.ParseEnvelope(await response.Content.ReadAsStringAsync());
        Assert.Equal("unauthorized", JsonAssert.Error(unauthorized).GetProperty("code").GetString());

        using var badRequest = new HttpRequestMessage(HttpMethod.Post, "api/sessions");
        badRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", metadata.Token);
        using var badResponse = await http.SendAsync(badRequest);
        var envelope = JsonAssert.ParseEnvelope(await badResponse.Content.ReadAsStringAsync());
        Assert.Equal("profile_required", JsonAssert.Error(envelope).GetProperty("code").GetString());

        await server.StopAsync();

        var invalidConfig = temp.File("invalid.json");
        await File.WriteAllTextAsync(invalidConfig, """{"format":"secs-sim","version":1,"profiles":[]}""");
        var invalid = await Assert.ThrowsAsync<CliException>(() =>
            HostServer.StartAsync(new HostServerOptions(instance + "x", invalidConfig, logPath, Port: 0)));
        Assert.Equal("config_invalid", invalid.Code);
        Assert.NotNull(invalid.Path);

        var missing = await Assert.ThrowsAsync<CliException>(() =>
            HostServer.StartAsync(new HostServerOptions(instance + "y", temp.File("missing.json"), logPath, Port: 0)));
        Assert.Equal("config_not_found", missing.Code);
    }

    [Fact]
    public async Task CliAppReturnsJsonEnvelopesAndExitCodes()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var configPath = temp.File("config.json");
        await File.WriteAllTextAsync(configPath, TestPorts.ExampleConfig(TestPorts.Free()));

        var validateOut = new StringWriter();
        var validateCode = await CliApp.RunAsync(
            ["validate", configPath],
            validateOut,
            TextWriter.Null);
        Assert.Equal(0, validateCode);
        var validateEnvelope = JsonAssert.ParseEnvelope(validateOut.ToString());
        Assert.Equal(2, JsonAssert.Data(validateEnvelope).GetProperty("profiles").GetArrayLength());

        var badOut = new StringWriter();
        var badCode = await CliApp.RunAsync(
            ["validate", temp.File("missing.json")],
            badOut,
            TextWriter.Null);
        Assert.Equal(2, badCode);
        Assert.Equal("config_not_found", JsonAssert.Error(JsonAssert.ParseEnvelope(badOut.ToString())).GetProperty("code").GetString());

        var usageOut = new StringWriter();
        var usageCode = await CliApp.RunAsync(["send", "only-one"], usageOut, TextWriter.Null);
        Assert.Equal(2, usageCode);
        Assert.Equal("usage_error", JsonAssert.Error(JsonAssert.ParseEnvelope(usageOut.ToString())).GetProperty("code").GetString());

        var notStartedOut = new StringWriter();
        var notStartedCode = await CliApp.RunAsync(["status", "--instance", "nope"], notStartedOut, TextWriter.Null);
        Assert.Equal(4, notStartedCode);
        Assert.Equal("not_started", JsonAssert.Error(JsonAssert.ParseEnvelope(notStartedOut.ToString())).GetProperty("code").GetString());

        var instance = "cli-" + Guid.NewGuid().ToString("N")[..8];
        var logPath = temp.File("log.jsonl");
        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, configPath, logPath, Port: 0));

        var statusOut = new StringWriter();
        var statusCode = await CliApp.RunAsync(["status", "--instance", instance], statusOut, TextWriter.Null);
        Assert.Equal(0, statusCode);
        var statusData = JsonAssert.Data(JsonAssert.ParseEnvelope(statusOut.ToString()));
        Assert.Equal(2, statusData.GetProperty("profiles").GetArrayLength());

        var openOut = new StringWriter();
        var openCode = await CliApp.RunAsync(["open", "eqp", "--instance", instance], openOut, TextWriter.Null);
        Assert.Equal(0, openCode);
        var openData = JsonAssert.Data(JsonAssert.ParseEnvelope(openOut.ToString()));
        Assert.Equal("eqp", openData.GetProperty("profile").GetString());
        var sessionId = openData.GetProperty("sessionId").GetString()!;

        var stateOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["state", sessionId, "--instance", instance], stateOut, TextWriter.Null));
        Assert.Equal(sessionId, JsonAssert.Data(JsonAssert.ParseEnvelope(stateOut.ToString())).GetProperty("sessionId").GetString());

        var logsOut = new StringWriter();
        Assert.Equal(
            0,
            await CliApp.RunAsync(["logs", "--session-id", sessionId, "--instance", instance, "--pretty"], logsOut, TextWriter.Null));
        var logsData = JsonAssert.Data(JsonAssert.ParseEnvelope(logsOut.ToString()));
        Assert.True(logsData.GetProperty("total").GetInt32() >= 1);
        Assert.Equal(
            sessionId,
            logsData.GetProperty("entries")[0].GetProperty("sessionId").GetString());

        var closeOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["close", sessionId, "--instance", instance], closeOut, TextWriter.Null));
        Assert.True(JsonAssert.Data(JsonAssert.ParseEnvelope(closeOut.ToString())).GetProperty("closed").GetBoolean());

        var stopOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["stop", "--instance", instance], stopOut, TextWriter.Null));
        Assert.True(JsonAssert.Data(JsonAssert.ParseEnvelope(stopOut.ToString())).GetProperty("stopped").GetBoolean());
        Assert.Null(RuntimeStore.ReadMetadata(instance));

        var stopAgainOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["stop", "--instance", instance], stopAgainOut, TextWriter.Null));
        Assert.False(JsonAssert.Data(JsonAssert.ParseEnvelope(stopAgainOut.ToString())).GetProperty("stopped").GetBoolean());
    }
}
