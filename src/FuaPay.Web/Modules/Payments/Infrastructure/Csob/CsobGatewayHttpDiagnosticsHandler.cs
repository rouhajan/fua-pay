using System.Diagnostics;

using Microsoft.Extensions.Logging;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

// Deliberately never log URI, headers, body, raw exception or any untrusted
// request/response data. The typed client retains all transport and signature checks.
internal sealed class CsobGatewayHttpDiagnosticsHandler(
    ILogger<CsobGatewayHttpDiagnosticsHandler> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var operation = ClassifyOperation(request.RequestUri);

        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            logger.LogInformation(
                "CSOB HTTP {Operation} returned status {StatusCode} in {ElapsedMs} ms.",
                operation, (int)response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (OperationCanceledException)
        {
            LogFailure(operation, "cancelled-or-timeout", started);
            throw;
        }
        catch (HttpRequestException)
        {
            LogFailure(operation, "transport-error", started);
            throw;
        }
        catch
        {
            LogFailure(operation, "unexpected-error", started);
            throw;
        }
    }

    private void LogFailure(string operation, string outcome, long started) =>
        logger.LogWarning(
            "CSOB HTTP {Operation} ended with {Outcome} in {ElapsedMs} ms.",
            operation, outcome,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    private static string ClassifyOperation(Uri? uri)
    {
        var path = uri is { IsAbsoluteUri: true } ? uri.AbsolutePath : "";
        if (path.Equals("/api/v1.9/payment/init", StringComparison.Ordinal))
            return "payment/init";
        if (path.StartsWith("/api/v1.9/payment/status/", StringComparison.Ordinal))
            return "payment/status";
        if (path.Equals("/api/v1.9/payment/reverse", StringComparison.Ordinal))
            return "payment/reverse";
        if (path.Equals("/api/v1.9/payment/refund", StringComparison.Ordinal))
            return "payment/refund";
        if (path.Equals("/api/v1.9/echo", StringComparison.Ordinal) ||
            path.StartsWith("/api/v1.9/echo/", StringComparison.Ordinal))
            return "echo";
        return "unknown";
    }
}
