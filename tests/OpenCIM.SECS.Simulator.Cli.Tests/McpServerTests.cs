using System.Text;
using System.Text.Json;

namespace OpenCim.Secs.Simulator.Cli.Tests;

public sealed class McpServerTests
{
    [Fact]
    public async Task McpStdioExposesEightToolsAndCallsHostApi()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var configPath = temp.File("config.json");
        var logPath = temp.File("log.jsonl");
        await File.WriteAllTextAsync(configPath, TestPorts.ExampleConfig(TestPorts.Free()));
        var instance = "mcp-" + Guid.NewGuid().ToString("N")[..8];
        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, configPath, logPath, Port: 0));

        var requests = string.Join(
            "\n",
            """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"secs_sim_start","arguments":{"configPath":"CONFIG_PATH"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"secs_sim_open_session","arguments":{"profile":"eqp"}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"secs_sim_get_state","arguments":{}}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"secs_sim_send","arguments":{"sessionId":"S9999","name":"Missing"}}}
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"secs_sim_read_log","arguments":{"limit":5,"offset":0}}}
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"secs_sim_flush","arguments":{}}}
            {"jsonrpc":"2.0","id":9,"method":"unknown/method"}
            {"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"not_a_tool","arguments":{}}}
            """.Replace("\"CONFIG_PATH\"", JsonSerializer.Serialize(configPath), StringComparison.Ordinal));
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(requests + "\n"));
        using var output = new MemoryStream();
        using var stderr = new StringWriter();

        var exitCode = await McpStdioServer.RunAsync(instance, input, output, stderr);
        Assert.Equal(0, exitCode);
        output.Position = 0;
        var lines = (await new StreamReader(output, Encoding.UTF8).ReadToEndAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(10, lines.Length);
        var responses = lines.Select(line => JsonAssert.ParseEnvelope(line)).ToDictionary(
            element => element.GetProperty("id").GetInt32());

        Assert.Equal("2025-03-26", responses[1].GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("secssim", responses[1].GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.False(responses[1].GetProperty("result").GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean());

        var toolNames = responses[2].GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            [
                "secs_sim_close_session",
                "secs_sim_flush",
                "secs_sim_get_state",
                "secs_sim_open_session",
                "secs_sim_read_log",
                "secs_sim_send",
                "secs_sim_shutdown",
                "secs_sim_start",
            ],
            toolNames);

        var startEnvelope = JsonAssert.ParseEnvelope(ToolText(responses[3]));
        Assert.Equal(instance, JsonAssert.Data(startEnvelope).GetProperty("instance").GetString());

        var openEnvelope = JsonAssert.ParseEnvelope(ToolText(responses[4]));
        var openData = JsonAssert.Data(openEnvelope);
        Assert.Equal("eqp", openData.GetProperty("profile").GetString());
        Assert.Equal("S0001", openData.GetProperty("sessionId").GetString());

        var stateEnvelope = JsonAssert.ParseEnvelope(ToolText(responses[5]));
        Assert.Equal(1, JsonAssert.Data(stateEnvelope).GetProperty("sessions").GetArrayLength());

        Assert.True(responses[6].GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(
            "session_not_found",
            JsonAssert.Error(JsonAssert.ParseEnvelope(ToolText(responses[6]))).GetProperty("code").GetString());

        var logsEnvelope = JsonAssert.ParseEnvelope(ToolText(responses[7]));
        var logsData = JsonAssert.Data(logsEnvelope);
        Assert.Equal(5, logsData.GetProperty("limit").GetInt32());
        Assert.True(logsData.GetProperty("total").GetInt32() >= 1);

        Assert.True(JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[8]))).GetProperty("flushed").GetBoolean());
        Assert.Equal(-32601, responses[9].GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, responses[10].GetProperty("error").GetProperty("code").GetInt32());
        Assert.True(string.IsNullOrEmpty(stderr.ToString()));

        await server.StopAsync();
    }

    [Fact]
    public async Task McpStartRequiresConfigPathWhenNotRunning()
    {
        using var temp = new TempDirectory();
        using var runtime = new RuntimeScope(temp.File("runtime"));
        var instance = "mcp-start-" + Guid.NewGuid().ToString("N")[..8];
        var requests = string.Join(
            "\n",
            """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"secs_sim_start","arguments":{}}}
            """);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(requests + "\n"));
        using var output = new MemoryStream();

        Assert.Equal(0, await McpStdioServer.RunAsync(instance, input, output, TextWriter.Null));
        output.Position = 0;
        var lines = (await new StreamReader(output, Encoding.UTF8).ReadToEndAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var startResponse = JsonAssert.ParseEnvelope(lines[1]);
        var startResult = startResponse.GetProperty("result");
        Assert.True(startResult.GetProperty("isError").GetBoolean());
        var envelope = JsonAssert.ParseEnvelope(ToolText(startResponse));
        Assert.Equal("usage_error", JsonAssert.Error(envelope).GetProperty("code").GetString());
    }

    private static string ToolText(JsonElement response)
    {
        Assert.True(response.TryGetProperty("result", out var result), response.GetRawText());
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }
}
