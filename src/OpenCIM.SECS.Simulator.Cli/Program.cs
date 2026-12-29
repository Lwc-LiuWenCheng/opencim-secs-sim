using System.Runtime.InteropServices;
using System.Text;

namespace OpenCim.Secs.Simulator.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        using var sigterm = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                cts.Cancel();
            });

        if (args.Length > 0 && args[0] == "mcp")
        {
            return await RunMcpAsync(args, cts.Token).ConfigureAwait(false);
        }

        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        return await CliApp.RunAsync(args, stdout, stderr, cts.Token).ConfigureAwait(false);
    }

    private static async Task<int> RunMcpAsync(string[] args, CancellationToken cancellationToken)
    {
        string? instance = null;
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--instance")
            {
                if (i + 1 >= args.Length)
                {
                    await Console.Error.WriteLineAsync("secssim mcp: --instance 需要一个值。").ConfigureAwait(false);
                    return 2;
                }

                instance = args[++i];
            }
            else if (token.StartsWith("--instance=", StringComparison.Ordinal))
            {
                instance = token["--instance=".Length..];
            }
            else
            {
                await Console.Error.WriteLineAsync($"secssim mcp: 未知参数 {token}").ConfigureAwait(false);
                return 2;
            }
        }

        if (string.IsNullOrEmpty(instance))
        {
            instance = Environment.GetEnvironmentVariable("SECSSIM_INSTANCE");
        }

        instance = string.IsNullOrEmpty(instance) ? RuntimeStore.DefaultInstance : instance;
        try
        {
            RuntimeStore.ValidateInstance(instance);
        }
        catch (CliException ex)
        {
            await Console.Error.WriteLineAsync($"secssim mcp: {ex.Message}").ConfigureAwait(false);
            return ex.ExitCode;
        }

        await using var stdin = Console.OpenStandardInput();
        await using var stdout = Console.OpenStandardOutput();
        return await McpStdioServer.RunAsync(
            instance,
            stdin,
            stdout,
            Console.Error,
            cancellationToken).ConfigureAwait(false);
    }
}
