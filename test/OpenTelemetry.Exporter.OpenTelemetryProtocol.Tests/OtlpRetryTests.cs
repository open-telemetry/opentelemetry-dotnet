// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Net;
#if NETFRAMEWORK
using System.Net.Http;
#endif
using System.Net.Http.Headers;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Transmission;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Tests;

public class OtlpRetryTests
{
    public static TheoryData<string> GrpcRetryTestData => GrpcRetryTestCase.GetGrpcTestCases();

    public static TheoryData<string> HttpRetryTestData => HttpRetryTestCase.GetHttpTestCases();

#if NET
    [Theory]
    [InlineData(HttpRequestError.ConnectionError, null, true)]
    [InlineData(HttpRequestError.InvalidResponse, null, false)]
    [InlineData(HttpRequestError.UserAuthenticationError, null, false)]
    [InlineData(HttpRequestError.ProxyTunnelError, HttpStatusCode.ProxyAuthenticationRequired, false)]
    [InlineData(HttpRequestError.ProxyTunnelError, HttpStatusCode.BadGateway, true)]
    [InlineData(HttpRequestError.ProxyTunnelError, HttpStatusCode.ServiceUnavailable, true)]
    public void IsRetryableHttpRequestErrorTest(HttpRequestError error, HttpStatusCode? statusCode, bool expected)
    {
        var exception = new HttpRequestException(error, statusCode: statusCode);
        var response = new ExportClientHttpResponse(false, default, null, exception);

        Assert.Equal(expected, OtlpRetry.IsRetryable(response));
    }

    [Fact]
    public void InvalidResponseCausedByResponseEndedIsRetryableTest()
    {
        var exception = new HttpRequestException(
            HttpRequestError.InvalidResponse,
            inner: new HttpIOException(
                HttpRequestError.InvalidResponse,
                innerException: new HttpIOException(HttpRequestError.ResponseEnded)));
        var response = new ExportClientHttpResponse(
            success: false,
            deadlineUtc: DateTime.UtcNow.AddMinutes(1),
            response: null,
            exception: exception);

        Assert.True(OtlpRetry.TryGetHttpRetryResult(response, OtlpRetry.InitialBackoffMilliseconds, out _));
        Assert.True(OtlpRetry.IsRetryable(response));
    }
#endif

    [Fact]
    public void IsRetryable_GrpcUnexpectedExceptionResponse_ReturnsTrue()
    {
        // OtlpGrpcExportClient catches unexpected exceptions and returns a response with
        // StatusCode.Unavailable so that any blob written to persistent storage is retained
        // rather than deleted. Guard that the classification stays retryable.
        var response = new ExportClientGrpcResponse(
            success: false,
            deadlineUtc: DateTime.UtcNow.AddSeconds(10),
            exception: new InvalidOperationException("unexpected"),
            status: new Status(StatusCode.Unavailable, "Unexpected error - retryable"),
            grpcStatusDetailsHeader: null);

        Assert.True(OtlpRetry.IsRetryable(response));
    }

    [Theory]
    [MemberData(nameof(GrpcRetryTestData))]
    public void TryGetGrpcRetryResultTest(string testCaseName)
    {
        var testCase = GrpcRetryTestCase.GetTestCase(testCaseName);
        var attempts = 0;
        var nextRetryDelayMilliseconds = OtlpRetry.InitialBackoffMilliseconds;

        foreach (var retryAttempt in testCase.RetryAttempts)
        {
            ++attempts;
            Assert.NotNull(retryAttempt.Response.Status);
            var statusCode = retryAttempt.Response.Status.Value.StatusCode;
            var deadline = retryAttempt.Response.DeadlineUtc;
            var trailers = retryAttempt.Response.GrpcStatusDetailsHeader;
            var success = OtlpRetry.TryGetGrpcRetryResult(retryAttempt.Response, nextRetryDelayMilliseconds, out var retryResult);

            Assert.Equal(retryAttempt.ExpectedSuccess, success);

            if (!success)
            {
                Assert.Equal(testCase.ExpectedRetryAttempts, attempts);
                break;
            }

            if (retryResult.Throttled)
            {
                Assert.Equal(retryAttempt.ExpectedRetryDelay, retryResult.RetryDelay);
            }
            else
            {
                Assert.True(retryResult.RetryDelay >= TimeSpan.Zero);
                Assert.True(retryResult.RetryDelay < TimeSpan.FromMilliseconds(nextRetryDelayMilliseconds));
            }

            Assert.Equal(retryAttempt.ExpectedNextRetryDelayMilliseconds, retryResult.NextRetryDelayMilliseconds);

            nextRetryDelayMilliseconds = retryResult.NextRetryDelayMilliseconds;
        }

        Assert.Equal(testCase.ExpectedRetryAttempts, attempts);
    }

    [Theory]
    [MemberData(nameof(HttpRetryTestData))]
    public void TryGetHttpRetryResultTest(string testCaseName)
    {
        var testCase = HttpRetryTestCase.GetTestCase(testCaseName);
        var attempts = 0;
        var nextRetryDelayMilliseconds = OtlpRetry.InitialBackoffMilliseconds;

        foreach (var retryAttempt in testCase.RetryAttempts)
        {
            ++attempts;
            var statusCode = retryAttempt.Response.StatusCode;
            var deadline = retryAttempt.Response.DeadlineUtc;
            var headers = retryAttempt.Response.Headers;
            var success = OtlpRetry.TryGetHttpRetryResult(retryAttempt.Response, nextRetryDelayMilliseconds, out var retryResult);

            Assert.Equal(retryAttempt.ExpectedSuccess, success);

            if (!success)
            {
                Assert.Equal(testCase.ExpectedRetryAttempts, attempts);
                break;
            }

            Assert.Equal(retryAttempt.ExpectedThrottled, retryResult.Throttled);

            if (retryResult.Throttled)
            {
                Assert.Equal(retryAttempt.ExpectedRetryDelay!.Value.TotalSeconds, retryResult.RetryDelay.TotalSeconds, retryAttempt.TimestampTolerance.TotalSeconds);
            }
            else
            {
                Assert.True(retryResult.RetryDelay >= TimeSpan.Zero);
                Assert.True(retryResult.RetryDelay < TimeSpan.FromMilliseconds(nextRetryDelayMilliseconds));
            }

            Assert.Equal(retryAttempt.ExpectedNextRetryDelayMilliseconds!.Value, retryResult.NextRetryDelayMilliseconds, retryAttempt.TimestampTolerance.TotalMilliseconds);

            nextRetryDelayMilliseconds = retryResult.NextRetryDelayMilliseconds;
        }

        Assert.Equal(testCase.ExpectedRetryAttempts, attempts);
    }

    [Fact]
    public void ZeroThrottleDelayDoesNotCauseAnUnthrottledRetryStorm()
    {
        const double TimeoutMilliseconds = 250;

        var exportClient = new AlwaysThrottledExportClient(
            GrpcRetryTestCase.GetThrottleDelayString(new Google.Protobuf.WellKnownTypes.Duration(), StatusCode.ResourceExhausted));

        using var handler = new OtlpExporterRetryTransmissionHandler(exportClient, TimeoutMilliseconds);

        Assert.False(handler.TrySubmitRequest([1, 2, 3], 3));

        Assert.True(
            exportClient.SendCount <= 10,
            $"Expected the retry rate to be throttled but saw {exportClient.SendCount} attempts in {TimeoutMilliseconds}ms.");
    }

    [Fact]
    public void RetryableStatusWithoutThrottleDelayDoesNotThrowOnAZeroBackoff()
    {
        var response = new ExportClientGrpcResponse(
            success: false,
            deadlineUtc: DateTime.UtcNow.AddHours(1),
            exception: null,
            status: new Status(StatusCode.Unavailable, "Error"),
            grpcStatusDetailsHeader: null);

        Assert.Null(Record.Exception(
            () => OtlpRetry.TryGetGrpcRetryResult(response, retryDelayMilliseconds: 0, out _)));
    }

    [Fact]
    public void LargeGrpcThrottleDelayExceedingIntMaxMillisecondsClampsToMaxBackoff()
    {
        var throttleDelay = TimeSpan.FromDays(30);
        var response = new ExportClientGrpcResponse(
            success: false,
            deadlineUtc: DateTime.UtcNow.AddDays(60),
            exception: null,
            status: new Status(StatusCode.ResourceExhausted, "Throttled"),
            grpcStatusDetailsHeader: GrpcRetryTestCase.GetThrottleDelayString(
                Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(throttleDelay),
                StatusCode.ResourceExhausted));

        var hasRetryResult = OtlpRetry.TryGetGrpcRetryResult(response, OtlpRetry.InitialBackoffMilliseconds, out var retryResult);
        Assert.True(
            hasRetryResult,
            $"Expected a retry result for status '{response.Status?.StatusCode}' with a 30-day retry-after header, but none was produced.");
        Assert.True(
            retryResult.Throttled,
            $"Expected the 30-day retry-after header to be reported as throttled, but RetryDelay was '{retryResult.RetryDelay}' and NextRetryDelayMilliseconds was {retryResult.NextRetryDelayMilliseconds}.");
        Assert.Equal(throttleDelay, retryResult.RetryDelay);
        Assert.Equal(5000, retryResult.NextRetryDelayMilliseconds);
    }

    [Fact]
    public void LargeHttpThrottleDelayExceedingIntMaxMillisecondsClampsToMaxBackoff()
    {
        var throttleDelay = TimeSpan.FromDays(30);
        using var httpResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        httpResponse.Headers.RetryAfter = new RetryConditionHeaderValue(throttleDelay);

        var response = new ExportClientHttpResponse(
            success: false,
            deadlineUtc: DateTime.UtcNow.AddDays(60),
            response: httpResponse,
            exception: null);

        var hasRetryResult = OtlpRetry.TryGetHttpRetryResult(response, OtlpRetry.InitialBackoffMilliseconds, out var retryResult);
        Assert.True(
            hasRetryResult,
            $"Expected a retry result for status '{HttpStatusCode.ServiceUnavailable}' with a 30-day Retry-After header, but none was produced.");
        Assert.True(
            retryResult.Throttled,
            $"Expected the 30-day Retry-After header to be reported as throttled, but RetryDelay was '{retryResult.RetryDelay}' and NextRetryDelayMilliseconds was {retryResult.NextRetryDelayMilliseconds}.");
        Assert.Equal(throttleDelay, retryResult.RetryDelay);
        Assert.Equal(5000, retryResult.NextRetryDelayMilliseconds);
    }

    [Fact]
    public async Task ConcurrentRetryDelayCalculationProducesValidJitter()
    {
        var response = new ExportClientGrpcResponse(
            success: false,
            deadlineUtc: DateTime.UtcNow.AddHours(1),
            exception: null,
            status: new Status(StatusCode.Unavailable, "Unavailable"),
            grpcStatusDetailsHeader: null);

        var tasks = new Task[8];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(
                () =>
                {
                    for (var j = 0; j < 200; j++)
                    {
                        Assert.True(
                            OtlpRetry.TryGetGrpcRetryResult(response, OtlpRetry.InitialBackoffMilliseconds, out var retryResult),
                            $"Expected a retry result for status Unavailable (iteration {j}).");
                        Assert.False(retryResult.Throttled);
                        Assert.InRange(retryResult.RetryDelay, TimeSpan.Zero, TimeSpan.FromMilliseconds(OtlpRetry.InitialBackoffMilliseconds - 1));
                        Assert.Equal(1500, retryResult.NextRetryDelayMilliseconds);
                    }
                },
                TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(tasks);
    }

    private sealed class AlwaysThrottledExportClient(string grpcStatusDetailsHeader) : IExportClient
    {
        public int SendCount { get; private set; }

        public ExportClientResponse SendExportRequest(byte[] buffer, int contentLength, DateTime deadlineUtc, CancellationToken cancellationToken = default)
        {
            this.SendCount++;

            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: null,
                status: new Status(StatusCode.ResourceExhausted, "Throttled"),
                grpcStatusDetailsHeader: grpcStatusDetailsHeader);
        }

        public bool Shutdown(int timeoutMilliseconds) => true;
    }
}
