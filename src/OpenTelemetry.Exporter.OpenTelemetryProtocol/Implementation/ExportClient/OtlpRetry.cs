// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Headers;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;

/// <summary>
/// Implementation of the OTLP retry policy used by both OTLP/gRPC and OTLP/HTTP.
///
/// OTLP/gRPC
/// https://github.com/open-telemetry/opentelemetry-proto/blob/main/docs/specification.md#failures
///
/// OTLP/HTTP
/// https://github.com/open-telemetry/opentelemetry-proto/blob/main/docs/specification.md#failures-1
///
/// The specification requires retries use an exponential backoff strategy,
/// but does not provide specifics for the implementation. As such, this
/// implementation is inspired by the retry strategy provided by
/// Grpc.Net.Client which implements the gRPC retry specification.
///
/// Grpc.Net.Client retry implementation
/// https://github.com/grpc/grpc-dotnet/blob/83d12ea1cb628156c990243bc98699829b88738b/src/Grpc.Net.Client/Internal/Retry/RetryCall.cs#L94
///
/// gRPC retry specification
/// https://github.com/grpc/proposal/blob/master/A6-client-retries.md
///
/// The gRPC retry specification outlines configurable parameters used in its
/// exponential backoff strategy: initial backoff, max backoff, backoff
/// multiplier, and max retry attempts. The OTLP specification does not declare
/// a similar set of parameters, so this implementation uses fixed settings.
/// Furthermore, since the OTLP spec does not specify a max number of attempts,
/// this implementation will retry until the deadline is reached.
///
/// The throttling mechanism for OTLP differs from the throttling mechanism
/// described in the gRPC retry specification. See:
/// https://github.com/open-telemetry/opentelemetry-proto/blob/main/docs/specification.md#otlpgrpc-throttling.
/// </summary>
internal static class OtlpRetry
{
    public const int InitialBackoffMilliseconds = 1000;
    private const int MaxBackoffMilliseconds = 5000;
    private const double BackoffMultiplier = 1.5;
    private const int MinThrottleDelayMilliseconds = 100;

    private static readonly TimeSpan MinThrottleDelay = TimeSpan.FromMilliseconds(MinThrottleDelayMilliseconds);

    public static bool TryGetHttpRetryResult(ExportClientHttpResponse response, int retryDelayMilliseconds, out RetryResult retryResult)
    {
        retryResult = default;
        if (IsDeadlineExceeded(response.DeadlineUtc) || !IsRetryable(response))
        {
            return false;
        }

        var throttleDelay = ClampThrottleDelay(TryGetHttpRetryDelay(response.Headers));
        return TryCreateRetryResult(response.DeadlineUtc, throttleDelay, retryDelayMilliseconds, out retryResult);
    }

    /// <summary>
    /// Determines whether a failed gRPC export response represents a transient
    /// failure that is eligible to be retried, ignoring any deadline.
    /// </summary>
    /// <param name="response">The <see cref="ExportClientGrpcResponse" /> to check.</param>
    /// <returns>
    /// <see langword="true"/> if the failure is retryable; otherwise, <see langword="false"/>.
    /// </returns>
    public static bool IsRetryable(ExportClientGrpcResponse response)
    {
        if (response.Status == null)
        {
            return false;
        }

        var throttleDelay = GrpcStatusDeserializer.TryGetGrpcRetryDelay(response.GrpcStatusDetailsHeader, response.Status.Value.StatusCode);
        return IsGrpcStatusCodeRetryable(response.Status.Value.StatusCode, throttleDelay.HasValue);
    }

    /// <summary>
    /// Determines whether a failed HTTP export response represents a transient
    /// failure that is eligible to be retried, ignoring any deadline.
    /// </summary>
    /// <param name="response">The <see cref="ExportClientHttpResponse"/> to check.</param>
    /// <returns>
    /// <see langword="true"/> if the failure is retryable; otherwise, <see langword="false"/>.
    /// </returns>
    public static bool IsRetryable(ExportClientHttpResponse response)
        => response.StatusCode is { } statusCode
            ? IsHttpStatusCodeRetryable(statusCode)
            : IsHttpRequestExceptionRetryable(response.Exception);

    public static bool TryGetGrpcRetryResult(ExportClientGrpcResponse response, int retryDelayMilliseconds, out RetryResult retryResult)
    {
        retryResult = default;

        if (response.Status != null)
        {
            if (IsDeadlineExceeded(response.DeadlineUtc))
            {
                return false;
            }

            var grpcThrottleDelay = GrpcStatusDeserializer.TryGetGrpcRetryDelay(
                response.GrpcStatusDetailsHeader,
                response.Status.Value.StatusCode);
            var retryable = IsGrpcStatusCodeRetryable(response.Status.Value.StatusCode, grpcThrottleDelay.HasValue);

            if (!retryable)
            {
                return false;
            }

            var throttleDelay = ClampThrottleDelay(
                grpcThrottleDelay ?? TryGetHttpRetryDelay(response.HttpResponseHeaders));
            return TryCreateRetryResult(response.DeadlineUtc, throttleDelay, retryDelayMilliseconds, out retryResult);
        }

        return false;
    }

    private static bool TryCreateRetryResult(DateTime? deadline, TimeSpan? throttleDelay, int nextRetryDelayMilliseconds, out RetryResult retryResult)
    {
        var delayDuration = throttleDelay ?? TimeSpan.FromMilliseconds(GetRandomNumber(0, nextRetryDelayMilliseconds));

        if (WouldExceedDeadline(deadline, delayDuration))
        {
            retryResult = default;
            return false;
        }

        var nextRetryDelay = throttleDelay is { } throttleDelayValue
            ? CalculateNextRetryDelay(throttleDelayValue)
            : CalculateNextRetryDelay(nextRetryDelayMilliseconds);

        retryResult = new RetryResult(throttleDelay.HasValue, delayDuration, nextRetryDelay);
        return true;
    }

    // This implementation is internal, and it is guaranteed that deadline is UTC.
    private static bool IsDeadlineExceeded(DateTime? deadline)
        => deadline.HasValue && deadline <= DateTime.UtcNow;

    /// <summary>
    /// Checks if the delay would exceed the deadline. This is used to determine if a retry
    /// should be attempted based on the remaining time until the deadline.
    /// </summary>
    /// <param name="deadline">The deadline value.</param>
    /// <param name="delay">The delay duration.</param>
    /// <returns>
    /// <see langword="true"/> if the delay would exceed the deadline; otherwise, <see langword="false"/>.
    /// </returns>
    private static bool WouldExceedDeadline(DateTime? deadline, TimeSpan delay)
        => deadline is { } value && delay >= value - DateTime.UtcNow;

    /// <summary>
    /// Applies <see cref="MinThrottleDelayMilliseconds"/> as a lower bound to a throttle delay
    /// supplied by the server so that a misbehaving endpoint cannot switch throttling off
    /// entirely by asking for a zero-length delay.
    /// </summary>
    /// <param name="throttleDelay">The delay requested by the server, if any.</param>
    /// <returns>The clamped delay, or <see langword="null"/> if the server did not request one.</returns>
    private static TimeSpan? ClampThrottleDelay(TimeSpan? throttleDelay)
        => throttleDelay is { } delay && delay < MinThrottleDelay ? MinThrottleDelay : throttleDelay;

    private static int CalculateNextRetryDelay(TimeSpan throttleDelay)
    {
        var throttleDelayMilliseconds = throttleDelay.TotalMilliseconds;
        if (throttleDelayMilliseconds >= MaxBackoffMilliseconds)
        {
            return MaxBackoffMilliseconds;
        }

        if (throttleDelayMilliseconds <= 0)
        {
            return MinThrottleDelayMilliseconds;
        }

        return CalculateNextRetryDelay(Convert.ToInt32(throttleDelayMilliseconds));
    }

    private static int CalculateNextRetryDelay(int nextRetryDelayMilliseconds)
    {
        var nextMilliseconds = Math.Min(nextRetryDelayMilliseconds * BackoffMultiplier, MaxBackoffMilliseconds);

        // Clamp to a non-zero minimum so the backoff cannot collapse to zero
        return nextMilliseconds <= MinThrottleDelayMilliseconds
            ? MinThrottleDelayMilliseconds
            : Convert.ToInt32(nextMilliseconds);
    }

    private static TimeSpan? TryGetHttpRetryDelay(HttpResponseHeaders? responseHeaders)
    {
        if (responseHeaders?.RetryAfter is not { } retryAfter)
        {
            return null;
        }

        if (retryAfter.Delta is { } delta)
        {
            return delta;
        }

        if (retryAfter.Date is { } date)
        {
            var utcNow = DateTimeOffset.UtcNow;
            var delay = date - utcNow;

            if (delay > TimeSpan.Zero)
            {
                return delay;
            }
        }

        return null;
    }

#pragma warning disable IDE0072 // Add missing cases
    private static bool IsGrpcStatusCodeRetryable(StatusCode statusCode, bool hasRetryDelay) => statusCode switch
#pragma warning restore IDE0072 // Add missing cases
    {
        StatusCode.Cancelled or StatusCode.DeadlineExceeded or StatusCode.Aborted or StatusCode.OutOfRange or StatusCode.Unavailable or StatusCode.DataLoss => true,
        StatusCode.ResourceExhausted => hasRetryDelay,
        _ => false,
    };

#pragma warning disable IDE0072 // Add missing cases
    private static bool IsHttpStatusCodeRetryable(HttpStatusCode statusCode) => statusCode switch
#pragma warning restore IDE0072 // Add missing cases
    {
        HttpStatusCode.RequestTimeout => true,
#if NETSTANDARD2_1_OR_GREATER || NET
        HttpStatusCode.TooManyRequests => true,
#else
        (HttpStatusCode)429 => true,
#endif
        HttpStatusCode.BadGateway => true,
        HttpStatusCode.ServiceUnavailable => true,
        HttpStatusCode.GatewayTimeout => true,
        _ => false,
    };

    private static bool IsHttpRequestExceptionRetryable(Exception? exception)
    {
        if (exception is ResponseSizeLimitExceededException)
        {
            // Requests with responses that are too large must not be retried
            return false;
        }

#if NET
        if (exception is not HttpRequestException httpRequestException)
        {
            return true;
        }

        if (httpRequestException.StatusCode is { } statusCode)
        {
            return IsHttpStatusCodeRetryable(statusCode);
        }

        var httpRequestError = httpRequestException.HttpRequestError;
        if (httpRequestError == HttpRequestError.InvalidResponse)
        {
            var baseException = httpRequestException.GetBaseException();
            return baseException is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded };
        }

        return httpRequestError is not (
            HttpRequestError.ConfigurationLimitExceeded or
            HttpRequestError.ExtendedConnectNotSupported or
            HttpRequestError.UserAuthenticationError or
            HttpRequestError.VersionNegotiationError);
#else
        return true;
#endif
    }

    private static int GetRandomNumber(int min, int max)
    {
        if (max <= min)
        {
            // Avoid an invalid range causing an exception
            return min;
        }

        return ThreadSafeRandom.Next(min, max);
    }

    public readonly struct RetryResult
    {
        public readonly bool Throttled;
        public readonly TimeSpan RetryDelay;
        public readonly int NextRetryDelayMilliseconds;

        public RetryResult(bool throttled, TimeSpan retryDelay, int nextRetryDelayMilliseconds)
        {
            this.Throttled = throttled;
            this.RetryDelay = retryDelay;
            this.NextRetryDelayMilliseconds = nextRetryDelayMilliseconds;
        }
    }
}
