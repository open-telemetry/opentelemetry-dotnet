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
        out HttpHeaders? statusHeaders)
    {
        try
        {
#if NET
            var hasTrailingHeaders = trailingHeaders.NonValidated.Count > 0;
#else
            var hasTrailingHeaders = trailingHeaders.Any();
#endif

            statusHeaders = hasTrailingHeaders ? trailingHeaders : httpResponse.Headers;
            return TryGetStatusCore(statusHeaders, out status);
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

    public static bool TryGetStatusCore(HttpHeaders headers, out Status status)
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
        var grpcMessage = GetHeaderValue(headers, MessageTrailer);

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

    /// <summary>
    /// Gets the value of a header that is a comma-separated list, joining the values of
    /// the header if it was sent as more than one field, which is equivalent to one field
    /// with the values joined by commas (RFC 9110 section 5.3).
    /// </summary>
    /// <param name="headers">The headers to get the value from.</param>
    /// <param name="name">The name of the header.</param>
    /// <returns>The value of the header, or <see langword="null"/> if it was not sent.</returns>
    public static string? GetListHeaderValue(HttpHeaders? headers, string name)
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
#else
        if (!headers.TryGetValues(name, out var values))
        {
            return null;
        }
#endif

        var joined = string.Join(",", values);

        return joined.Length == 0 ? null : joined;
    }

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
