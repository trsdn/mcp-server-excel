using System.Globalization;
using System.Text.Json;
using FastCli;
using LocalDecisions;
using Sbroenne.ExcelMcp.Service;

namespace Sbroenne.ExcelMcp.CLI.Infrastructure;

internal sealed class FastInvocation(Func<ServiceRequest, Task<ServiceResponse>> dispatch, CancellationToken disconnected)
    : ICliRequestClientFactory, ICliRequestClient
{
    internal static async Task<string[]> RunAsync(string[] args, string stdin,
        Func<ServiceRequest, Task<ServiceResponse>> send, CancellationToken token)
    {
        if (args.Length == 0)
        {
            // An env: provider belongs to the caller; never reuse a daemon's process-local credentials.
            var settings = JsonSerializer.SerializeToElement(LocalDecision.Status());
            return settings.TryGetProperty("auth", out var auth) && auth.GetString() is "gh" or "none"
                ? [FastRoute.Fingerprint()] : [];
        }
        if (!FastRoute.Eligible(args))
            throw new ArgumentException("Unsupported native CLI command.");

        using var authScope = LocalDecision.RestrictDaemonAuth();
        using var reader = new StringReader(stdin);
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        using var client = new FastInvocation(send, token);
        var runtime = new CliCommandRuntime(client, reader, stdout, stderr, isOutputRedirected: true);
        var code = await Program.RunAsync(args, runtime, cancellationToken: token);
        return [code.ToString(CultureInfo.InvariantCulture), stdout.ToString(), stderr.ToString()];
    }

    public Task<ICliRequestClient> ConnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ICliRequestClient>(this);
    }

    public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        disconnected.ThrowIfCancellationRequested();
        return dispatch(request).WaitAsync(ServiceClient.DefaultRequestTimeout, disconnected);
    }

    public void Dispose() { }
}
