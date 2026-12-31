// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#nullable enable

// Copyright 2019 The gRPC Authors
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System.Globalization;
using System.Net;
#if NETFRAMEWORK
using System.Net.Http;
#endif
using System.Net.Http.Headers;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;

internal static class GrpcProtocolHelpers
{
    internal const string StatusTrailer = "grpc-status";
    internal const string MessageTrailer = "grpc-message";

    public static Status GetResponseStatus(HttpResponseMessage httpResponse, HttpHeaders trailingHeaders, out HttpHeaders? statusHeaders)
    {
        _ = TryGetResponseStatus(httpResponse, trailingHeaders, out var status, out statusHeaders);
        return status;
    }

    public static bool TryGetResponseStatus(
        HttpResponseMessage httpResponse,
        HttpHeaders trailingHeaders,
        out Status status,
        out HttpHeaders? statusHeaders,
        bool fallbackToHeadersWhenTrailersPresent = false,
        bool throwOnMultipleMessageValues = true)
    {
        try
        {
#if NET
            var hasTrailingHeaders = trailingHeaders.NonValidated.Count > 0;
#else
            var hasTrailingHeaders = trailingHeaders.Any();
#endif

            if (!fallbackToHeadersWhenTrailersPresent)
            {
                statusHeaders = hasTrailingHeaders ? trailingHeaders : httpResponse.Headers;
                return TryGetStatusCore(statusHeaders, out status, throwOnMultipleMessageValues);
            }

            if (hasTrailingHeaders && TryGetStatusCore(trailingHeaders, out status, throwOnMultipleMessageValues))
            {
                statusHeaders = trailingHeaders;
                return true;
            }

            if (TryGetStatusCore(httpResponse.Headers, out status, throwOnMultipleMessageValues))
            {
                statusHeaders = httpResponse.Headers;
                return true;
            }

            statusHeaders = null;
            status = Status.NoReply;
            return false;
        }
        catch (Exception ex)
        {
            // Handle error from parsing badly formed status
            statusHeaders = null;
            status = new Status(StatusCode.Internal, ex.Message, ex);
            return true;
        }
    }

    public static Status GetStatusCore(HttpHeaders headers) =>
        TryGetStatusCore(headers, out var status) ? status : Status.NoReply;

    public static bool TryGetStatusCore(HttpHeaders headers, out Status status, bool throwOnMultipleMessageValues = true)
    {
        var grpcStatus = GetHeaderValue(headers, StatusTrailer);

        // grpc-status is a required trailer
        if (grpcStatus == null)
        {
            status = Status.NoReply;
            return false;
        }

        if (!int.TryParse(grpcStatus, NumberStyles.None, CultureInfo.InvariantCulture, out var statusValue))
        {
            throw new InvalidOperationException("Unexpected grpc-status value: " + grpcStatus);
        }

        // grpc-message is optional
        // Always read the gRPC message from the same headers collection as the status
        var grpcMessage = GetHeaderValue(headers, MessageTrailer, throwOnMultipleMessageValues);

        if (!string.IsNullOrEmpty(grpcMessage))
        {
            // https://github.com/grpc/grpc/blob/master/doc/PROTOCOL-HTTP2.md#responses
            // The value portion of Status-Message is conceptually a Unicode string description of the error,
            // physically encoded as UTF-8 followed by percent-encoding.
            grpcMessage = Uri.UnescapeDataString(grpcMessage);
        }

        status = new Status((StatusCode)statusValue, grpcMessage ?? string.Empty);
        return true;
    }

    // https://grpc.github.io/grpc/core/md_doc_http-grpc-status-mapping.html
#pragma warning disable IDE0072 // Add missing cases
    public static StatusCode ResolveGrpcStatusCode(HttpStatusCode httpStatusCode) => httpStatusCode switch
#pragma warning restore IDE0072 // Add missing cases
    {
        HttpStatusCode.BadRequest => StatusCode.Internal,
        HttpStatusCode.Unauthorized => StatusCode.Unauthenticated,
        HttpStatusCode.Forbidden => StatusCode.PermissionDenied,
        HttpStatusCode.NotFound => StatusCode.Unimplemented,
#if NETSTANDARD2_1_OR_GREATER || NET
        HttpStatusCode.TooManyRequests => StatusCode.Unavailable,
#else
        (HttpStatusCode)429 => StatusCode.Unavailable,
#endif
        HttpStatusCode.BadGateway => StatusCode.Unavailable,
        HttpStatusCode.ServiceUnavailable => StatusCode.Unavailable,
        HttpStatusCode.GatewayTimeout => StatusCode.Unavailable,
        _ => StatusCode.Unknown,
    };

    public static string? GetHeaderValue(HttpHeaders? headers, string name, bool throwOnMultipleValues = true)
    {
        if (headers == null)
        {
            return null;
        }

#if NET
        if (!headers.NonValidated.TryGetValues(name, out var values))
        {
            return null;
        }

        using (var e = values.GetEnumerator())
        {
            if (!e.MoveNext())
            {
                return null;
            }

            var result = e.Current;
            if (!e.MoveNext())
            {
                return result;
            }
        }
#else
        if (!headers.TryGetValues(name, out var values))
        {
            return null;
        }

        // HttpHeaders appears to always return an array, but fallback to converting values to one just in case
        var valuesArray = values as string[] ?? values.ToArray();

        switch (valuesArray.Length)
        {
            case 0:
                return null;
            case 1:
                return valuesArray[0];
        }
#endif

        if (throwOnMultipleValues)
        {
            throw new InvalidOperationException($"Multiple {name} headers.");
        }

        return null;
    }
}
