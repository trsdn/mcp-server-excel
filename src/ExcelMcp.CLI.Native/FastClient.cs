using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sbroenne.ExcelMcp.CLI.Infrastructure;

namespace FastCli;

internal static class FastClient
{
    internal sealed record Reply(int ExitCode, string Output, string Error);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("ErrorHandling", "EXL002",
        Justification = "Only negotiation failures select managed fallback. Dispatch failures return an explicit unknown-outcome JSON error.")]
    internal static async Task<Reply?> TryRunAsync(string pipeName, string[] args, TextReader input)
    {
        if (!FastRoute.Eligible(args))
            return null;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(75).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            return null;
        }
        using var stream = new BufferedStream(pipe);
        try
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await ExchangeAsync(stream, 1, [], "", probe.Token).ConfigureAwait(false);
            if (!response.RootElement.TryGetProperty("result", out var fingerprint)
                || fingerprint.ValueKind != JsonValueKind.Array || fingerprint.GetArrayLength() != 1
                || fingerprint[0].GetString() != FastRoute.Fingerprint())
                return null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException)
        {
            return null;
        }

        // The probe cannot perform work. Once input is consumed or a command sent, never fall back or replay it.
        var stdin = FastRoute.PrepareInput(args) ? await input.ReadToEndAsync().ConfigureAwait(false) : "";
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return await DispatchAsync(stream, args, stdin).ConfigureAwait(false);
        }
        catch (Exception ex) when (args is ["session", "list", ..] && ex is IOException or OperationCanceledException)
        {
            var state = DaemonConnectionPolicy.ResolveTransportFailure(pipeName);
            var stopped = state.Name == DaemonConnectionPolicy.StoppedState;
            var result = new JsonObject
            {
                ["command"] = "session.list",
                ["success"] = stopped,
                ["durationMs"] = started.ElapsedMilliseconds,
                ["data"] = stopped
                    ? new JsonObject { ["daemonState"] = state.Name, ["sessions"] = new JsonArray(), ["count"] = 0 }
                    : new JsonObject { ["daemonState"] = state.Name, ["running"] = state.Running }
            };
            if (!stopped)
            {
                result["error"] = new JsonObject
                {
                    ["category"] = ex is OperationCanceledException ? "Timeout" : "ServiceUnavailable",
                    ["message"] = ex is OperationCanceledException ? "Service request timed out" : ex.Message
                };
            }
            return new Reply(stopped ? 0 : 1, result.ToJsonString() + Environment.NewLine, "");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            var failure = new JsonObject
            {
                ["command"] = args[0] == "session" ? $"session.{args[1]}" : args[0],
                ["success"] = false,
                ["durationMs"] = started.ElapsedMilliseconds,
                ["error"] = new JsonObject
                {
                    ["category"] = "ServiceUnavailable",
                    ["message"] = "The service response could not be confirmed. Do not repeat edits automatically.",
                    ["exceptionType"] = ex.GetType().Name,
                    ["innerError"] = ex.Message
                },
                ["partialState"] = new JsonObject
                {
                    ["outcome"] = "unknown",
                    ["message"] = "Excel work may still be running; inspect the affected session before further work."
                }
            };
            return new Reply(1, failure.ToJsonString() + Environment.NewLine, "");
        }
    }

    private static async Task<Reply> DispatchAsync(Stream stream, string[] args, string stdin)
    {
        // Each service operation has its own deadline. A single batch can legitimately exceed it.
        using var control = args is ["session", "list", ..] ? new CancellationTokenSource(FastRoute.ControlTimeout) : null;
        using var reply = await ExchangeAsync(stream, 2, args, stdin, control?.Token ?? CancellationToken.None).ConfigureAwait(false);
        if (!reply.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array
            || result.GetArrayLength() != 3 || !int.TryParse(result[0].GetString(), CultureInfo.InvariantCulture, out var exit))
        {
            var reason = reply.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message)
                ? message.GetString() : "Invalid response from the daemon.";
            throw new InvalidOperationException($"{reason} The command outcome is unknown.");
        }
        return new Reply(exit, result[1].GetString()!, result[2].GetString()!);
    }

    // StreamJsonRpc uses Content-Length framing. The NativeAOT client only needs one positional method.
    private static async Task<JsonDocument> ExchangeAsync(Stream stream, int id, string[] args, string input, CancellationToken token)
    {
        using var body = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteNumber("id", id);
            writer.WriteString("method", "fastCli.v1");
            writer.WriteStartArray("params");
            writer.WriteStartArray();
            foreach (var arg in args)
                writer.WriteStringValue(arg);
            writer.WriteEndArray();
            writer.WriteStringValue(input);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (body.Length > 63 * 1024 * 1024)
            throw new ArgumentException("Batch exceeds the fast pipe limit; use the managed CLI with a smaller batch.");
        var header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {body.Length}\r\n\r\n"));
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(body.GetBuffer().AsMemory(0, (int)body.Length), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);

        var buffer = new byte[4096];
        var count = 0;
        while (count < 4 || !buffer.AsSpan(count - 4, 4).SequenceEqual("\r\n\r\n"u8))
        {
            if (count == buffer.Length)
                throw new IOException("The daemon returned an oversized RPC header.");
            await stream.ReadExactlyAsync(buffer.AsMemory(count++, 1), token).ConfigureAwait(false);
        }
        var length = 0;
        foreach (var line in Encoding.ASCII.GetString(buffer, 0, count).Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                int.TryParse(line.AsSpan(15), CultureInfo.InvariantCulture, out length);
        }
        if (length is <= 0 or > 256 * 1024 * 1024)
            throw new IOException("Invalid RPC response size.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        var response = JsonDocument.Parse(payload);
        if (response.RootElement.TryGetProperty("id", out var responseId) && responseId.TryGetInt32(out var actual) && actual == id)
            return response;
        response.Dispose();
        throw new IOException("Unexpected RPC response ID.");
    }
}
