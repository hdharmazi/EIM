using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using ARM.Integration.EIM.Retry;
using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Resilience;

public sealed class SageSfFailureClassifier(ILogger<SageSfFailureClassifier>? logger = null) : IFailureClassifier
{
    public FailureDisposition Classify(Exception exception) => ClassifyVerdict(exception).Disposition;

    public FailureVerdict ClassifyVerdict(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var sawRetryable = false;

        foreach (var link in Unwrap(exception))
        {
            var single = ClassifySingle(link);

            if (single == FailureDisposition.Terminal && IsPositivelyTerminal(link))
            {
                Log(link, FailureDisposition.Terminal);
                return FailureVerdict.Rejected;
            }

            if (single == FailureDisposition.Retryable)
                sawRetryable = true;
        }

        var verdict = sawRetryable ? FailureVerdict.Retryable : FailureVerdict.Unclassified;
        Log(exception, verdict.Disposition);
        return verdict;
    }

    private static FailureDisposition ClassifySingle(Exception ex) => ex switch
    {
        // SF REST API errors (HttpRequestException wraps status)
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => FailureDisposition.Retryable,
        HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } => FailureDisposition.Retryable,
        HttpRequestException { StatusCode: HttpStatusCode.GatewayTimeout } => FailureDisposition.Retryable,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway } => FailureDisposition.Retryable,
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout } => FailureDisposition.Retryable,
        HttpRequestException { StatusCode: HttpStatusCode.InternalServerError } => FailureDisposition.Retryable,

        // SF client auth failure — transient token expiry (JWT re-auth should handle, but if it surfaces, retry)
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => FailureDisposition.Retryable,

        // SF definite rejection — bad request, not found, forbidden → terminal
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest } => FailureDisposition.Terminal,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => FailureDisposition.Terminal,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => FailureDisposition.Terminal,

        // Network / transport
        HttpRequestException => FailureDisposition.Retryable,
        SocketException => FailureDisposition.Retryable,
        TimeoutException => FailureDisposition.Retryable,

        // BOI COM errors — treat as transient (session may have dropped, COM server may be busy)
        COMException => FailureDisposition.Retryable,

        // SQL connectivity — transient
        Microsoft.Data.SqlClient.SqlException sqlEx when IsTransientSqlError(sqlEx.Number) =>
            FailureDisposition.Retryable,
        Microsoft.Data.SqlClient.SqlException => FailureDisposition.Terminal,

        // Data-shape errors — terminal (retrying won't fix bad data)
        System.Text.Json.JsonException => FailureDisposition.Terminal,
        FormatException => FailureDisposition.Terminal,
        InvalidOperationException => FailureDisposition.Terminal,
        ArgumentException => FailureDisposition.Terminal,

        _ => FailureDisposition.Terminal,
    };

    private static bool IsPositivelyTerminal(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest } => true,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => true,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => true,
        System.Text.Json.JsonException => true,
        FormatException => true,
        InvalidOperationException ioe when ioe.Message.Contains("missing", StringComparison.OrdinalIgnoreCase) => true,
        _ => false,
    };

    private static bool IsTransientSqlError(int number) => number switch
    {
        -2 => true,     // timeout
        20 => true,     // instance does not support encryption
        64 => true,     // connection was forcibly closed
        233 => true,    // connection broken
        10053 => true,  // transport-level error
        10054 => true,  // connection reset
        10060 => true,  // connection timed out
        40143 => true,  // throttling
        40197 => true,  // service error processing request
        40501 => true,  // service busy
        40613 => true,  // database unavailable
        49918 => true,  // not enough resources
        49919 => true,  // too many requests
        49920 => true,  // too many requests
        _ => false,
    };

    private void Log(Exception ex, FailureDisposition disposition)
    {
        logger?.LogDebug(
            "SageSF classified {ExceptionType} as {Disposition}: {Message}",
            ex.GetType().Name, disposition, ex.Message);
    }

    private static IEnumerable<Exception> Unwrap(Exception exception)
    {
        var pending = new Stack<Exception>();
        pending.Push(exception);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            yield return current;

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }
    }
}
