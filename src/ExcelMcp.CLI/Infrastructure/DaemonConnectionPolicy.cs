using Sbroenne.ExcelMcp.Service;

namespace Sbroenne.ExcelMcp.CLI.Infrastructure;

internal static partial class DaemonConnectionPolicy
{
    internal static readonly TimeSpan InitialProbeTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan StoppedConnectTimeout = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan ControlTimeout = FastCli.FastRoute.ControlTimeout;
    internal static readonly TimeSpan StartupReadyTimeout = TimeSpan.FromSeconds(30);

    internal static async Task<ServiceResponse> SendControlRequestAsync(
        string pipeName,
        ServiceRequest request,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        TimeSpan? connectTimeout = null)
    {
        var effectiveTimeout = timeout ?? ControlTimeout;
        using var client = new ServiceClient(
            pipeName,
            connectTimeout: connectTimeout ?? effectiveTimeout,
            requestTimeout: effectiveTimeout,
            useControlEndpoint: true);
        return await client.SendAsync(
            request,
            effectiveTimeout,
            cancellationToken);
    }

    internal static async Task<ServiceResponse> SendObservedControlRequestAsync(
        string pipeName,
        ServiceRequest request,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var deadline = OperationDeadline.Start(timeout ?? ControlTimeout);
        var observation = Observe(pipeName);
        var response = await SendControlRequestAsync(
            pipeName,
            request,
            cancellationToken,
            deadline.Remaining,
            observation.IsStopped ? StoppedConnectTimeout : null);

        // A startup marker can appear during the short connection probe.
        if (observation.IsStopped
            && IsTransportFailure(response)
            && !Observe(pipeName).IsStopped)
        {
            var remaining = deadline.Remaining;
            if (remaining > TimeSpan.Zero)
            {
                return await SendControlRequestAsync(
                    pipeName,
                    request,
                    cancellationToken,
                    remaining);
            }
        }

        return response;
    }

    internal static bool IsTransportFailure(ServiceResponse response) =>
        string.Equals(response.ErrorCategory, "Timeout", StringComparison.OrdinalIgnoreCase)
        || string.Equals(response.ErrorCategory, "ServiceUnavailable", StringComparison.OrdinalIgnoreCase);

    internal static DaemonFailureState ResolveFailureState(
        string pipeName,
        ServiceResponse response)
    {
        if (!IsTransportFailure(response))
        {
            return new DaemonFailureState(RunningState, Running: true);
        }

        return ResolveTransportFailure(pipeName);
    }
}
