// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Interface;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Utilities;
using EdFi.DataManagementService.Frontend.AspNetCore.Infrastructure;
using EdFi.DataManagementService.Frontend.AspNetCore.Infrastructure.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using AppSettings = EdFi.DataManagementService.Frontend.AspNetCore.Configuration.AppSettings;

namespace EdFi.DataManagementService.Frontend.AspNetCore;

/// <summary>
/// A thin static class that converts from ASP.NET Core to the DMS facade.
/// </summary>
public static class AspNetCoreFrontend
{
    internal static JsonSerializerOptions SharedSerializerOptions { get; } =
        new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

    private static async Task<string?> ExtractRawBodyFrom(HttpRequest request)
    {
        using StreamReader bodyReader = new(
            request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true
        );
        string requestBody = await bodyReader.ReadToEndAsync(request.HttpContext.RequestAborted);

        return string.IsNullOrEmpty(requestBody) ? null : requestBody;
    }

    /// <summary>
    /// Extracts form data from an HTTP request and converts it to a dictionary.
    /// </summary>
    private static async Task<Dictionary<string, string>> ExtractFormFrom(HttpRequest request)
    {
        var formCollection = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        return formCollection.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToString());
    }

    private const string ContentTypeHeaderName = "Content-Type";
    private const string AuthorizationHeaderName = "Authorization";
    private const string IfNoneMatchHeaderName = "If-None-Match";
    private const string AcceptHeaderName = "Accept";

    /// <summary>
    /// Headers that must reach core verbatim rather than through the blank-dropping,
    /// first-non-blank reduction in <see cref="ExtractHeadersFrom"/>: Content-Type (an explicit
    /// blank is rejected with 415) and Authorization (an explicit blank or a repeated header is
    /// a malformed header rejected with 401, distinct from a missing header, which reports
    /// "Authorization header is missing."), and If-None-Match (multiple values form one
    /// comma-separated entity-tag list whose members must all reach core).
    /// </summary>
    private static readonly string[] HeadersPreservedWhenExplicitlySent =
    [
        ContentTypeHeaderName,
        AuthorizationHeaderName,
        IfNoneMatchHeaderName,
    ];

    /// <summary>
    /// Takes an HttpRequest and returns its headers as a dictionary. Blank header values are
    /// dropped and multi-valued headers are reduced to their first non-blank value, except for
    /// the headers in <see cref="HeadersPreservedWhenExplicitlySent"/>, which are delivered
    /// verbatim (blank preserved, multiple values comma-joined) so core can validate the complete
    /// field value or apply list semantics, and for Accept, reduced to its first acceptable profile
    /// media type when it names one (see <see cref="FirstProfileMediaType"/>), or dropped when its
    /// first field begins with a profile that has quality zero and no profile is acceptable.
    /// </summary>
    private static Dictionary<string, string> ExtractHeadersFrom(HttpRequest request)
    {
        var headers = request
            .Headers.Select(h => new
            {
                h.Key,
                Value = h.Value.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)),
            })
            .Where(h => h.Value is not null)
            .ToDictionary(x => x.Key, x => x.Value!, StringComparer.OrdinalIgnoreCase);

        // The filtering above discards blank values and reduces a repeated header to its first
        // non-blank value. Normalize the preserved headers to their full comma-joined value so
        // an explicit blank reaches core as present-but-invalid and a multi-valued header is not
        // reduced before core can validate or interpret it. string.Join is used instead of
        // StringValues.ToString() because ToString() drops empty entries, which would silently
        // erase a blank duplicate sent alongside a valid value.
        foreach (string headerName in HeadersPreservedWhenExplicitlySent)
        {
            if (request.Headers.TryGetValue(headerName, out StringValues value))
            {
                headers[headerName] = string.Join(",", value.ToArray());
            }
        }

        if (FirstProfileMediaType(request) is { } profileMediaType)
        {
            headers[AcceptHeaderName] = profileMediaType;
        }
        else if (
            headers.TryGetValue(AcceptHeaderName, out string? accept)
            && ProfileHeaderParser.IsProfileMediaType(accept)
        )
        {
            // The first Accept field begins with a profile that has quality zero, and no other
            // profile is acceptable. Core would read that field as naming the profile, so drop it.
            headers.Remove(AcceptHeaderName);
        }

        return headers;
    }

    /// <summary>
    /// The first media type in the request's Accept header that names an Ed-Fi profile and does not
    /// have quality zero, or null when none does. DMS searches the repeated Accept fields in order,
    /// and the comma-separated entries within each field in order, so a standard type listed first
    /// cannot bypass a profile listed after it. This differs from ODS/API 7.3.2, which checks only
    /// the prefix of each raw Accept field and so skips a field that begins with application/json
    /// even when an Ed-Fi profile appears later in that field. A profile with quality zero is not
    /// acceptable (RFC 9110 §12.4.2), so the search skips it. Other quality values do not rank the
    /// profiles: the first acceptable one is selected. The list is split by ASP.NET, which keeps a
    /// quoted parameter containing a comma in one value. Core rejects a malformed first profile
    /// candidate.
    /// </summary>
    private static string? FirstProfileMediaType(HttpRequest request) =>
        Array.Find(request.Headers.GetCommaSeparatedValues(AcceptHeaderName), IsAcceptableProfileMediaType);

    private static bool IsAcceptableProfileMediaType(string mediaType) =>
        ProfileHeaderParser.IsProfileMediaType(mediaType) && !HasQualityZero(mediaType);

    /// <summary>
    /// Whether a media type's quality parameter is zero, such as <c>q=0</c> or <c>Q=0.000</c>. A
    /// media type that does not parse is not treated as having quality zero.
    /// </summary>
    private static bool HasQualityZero(string mediaType) =>
        MediaTypeWithQualityHeaderValue.TryParse(mediaType, out MediaTypeWithQualityHeaderValue? parsed)
        && parsed.Quality is <= 0;

    /// <summary>
    /// Takes an HttpRequest and returns its correlation ID as a normalized
    /// <see cref="TraceId"/>. This is the single ingestion point: both candidate sources - the
    /// configured client header and the server-generated identifier - are normalized here, so
    /// every downstream log event and error response body carries the identical value.
    /// </summary>
    /// <remarks>
    /// A client-supplied header that normalizes to nothing but whitespace falls through to the
    /// server-generated identifier, so blankness is tested after normalization rather than before
    /// it. Why: <c>reference/adr-correlation-id-normalization.md</c>.
    ///
    /// The test is <see cref="string.IsNullOrWhiteSpace(string?)"/> rather than a length check
    /// because whitespace is neither control nor format, and so is retained by the
    /// correlation-ID allowlist by design: an all-whitespace header would otherwise survive
    /// normalization intact and become the correlation ID. Kestrel strips leading and trailing
    /// ASCII optional whitespace, but decodes header bytes as Latin-1 by default, so U+00A0
    /// NO-BREAK SPACE - whitespace to .NET and not OWS to Kestrel - reaches here. Internal
    /// whitespace in a correlation ID is still accepted whole; only the all-blank case falls back.
    ///
    /// Total, and in particular does not surface <see cref="OptionsValidationException"/>, so no
    /// caller needs to guard this call.
    /// </remarks>
    public static TraceId ExtractTraceIdFrom(HttpRequest request, IOptions<AppSettings> options) =>
        IngestCorrelationIdFrom(request, options).TraceId;

    /// <summary>
    /// The key under which the one ingestion result for a request is cached on
    /// <see cref="HttpContext.Items"/>.
    /// </summary>
    /// <remarks>
    /// Namespaced rather than a bare word, because <c>HttpContext.Items</c> is shared with every
    /// other middleware, framework component and third-party package in the pipeline.
    /// </remarks>
    internal const string CorrelationIdItemsKey =
        "EdFi.DataManagementService.Frontend.CorrelationIdIngestion";

    /// <summary>
    /// <see cref="ExtractTraceIdFrom"/> plus the derived facts about what normalization did to a
    /// client-supplied value, for the one caller - <c>LoggingMiddleware</c> - that reports them.
    /// </summary>
    /// <remarks>
    /// Computed at most once per request and cached on <see cref="HttpContext.Items"/>, so
    /// "normalized once" is a property of the code rather than of the function happening to be
    /// pure. A cache miss still computes, so a caller that somehow runs ahead of the
    /// request-logging middleware simply becomes the one that populates it. Total: every request
    /// gets an ingestion, including one whose <c>AppSettings</c> cannot be read, through
    /// <see cref="IngestUnreadableConfiguration"/> below rather than through any caller's own
    /// fallback.
    /// </remarks>
    internal static CorrelationIdIngestion IngestCorrelationIdFrom(
        HttpRequest request,
        IOptions<AppSettings> options
    )
    {
        IDictionary<object, object?> items = request.HttpContext.Items;
        if (
            items.TryGetValue(CorrelationIdItemsKey, out object? cached)
            && cached is CorrelationIdIngestion ingested
        )
        {
            return ingested;
        }

        AppSettings appSettings;
        try
        {
            // The only statement here that can throw OptionsValidationException, and deliberately
            // the only one inside the try: a validation failure anywhere further down would be a
            // different fault with a different answer.
            appSettings = options.Value;
        }
        catch (OptionsValidationException)
        {
            return IngestUnreadableConfiguration(request.HttpContext);
        }

        int maxLength = appSettings.CorrelationIdMaxLength;
        string headerName = appSettings.CorrelationIdHeader;

        // Empty when the setting names no header or the request omits it, which is the same
        // starting point as a header sent empty. Normalize("") short-circuits to string.Empty,
        // so all three of those cases reach the fallback below through one code path.
        string clientSupplied =
            !string.IsNullOrEmpty(headerName)
            && request.Headers.TryGetValue(headerName, out StringValues headerValue)
                ? headerValue.ToString()
                : string.Empty;

        CorrelationIdNormalizer.NormalizationDetail detail = CorrelationIdNormalizer.NormalizeWithDetail(
            clientSupplied,
            maxLength
        );

        string normalized = detail.Value;
        bool fellBack = string.IsNullOrWhiteSpace(normalized);
        if (fellBack)
        {
            normalized = CorrelationIdNormalizer.Normalize(request.HttpContext.TraceIdentifier, maxLength);
        }

        // A header that was absent, disabled by configuration, or sent empty is not "a value the
        // client supplied", so nothing about it is reportable and the flags below are all false.
        // That is what keeps the normal path - which is the overwhelming majority of requests -
        // free of a per-request log line.
        bool clientSuppliedAValue = !string.IsNullOrEmpty(clientSupplied);

        CorrelationIdIngestion result = new(
            TraceId: new TraceId(normalized),
            ClientSuppliedAValue: clientSuppliedAValue,
            SuppliedLength: clientSupplied.Length,
            Truncated: clientSuppliedAValue && detail.Truncated,
            CharactersRemoved: clientSuppliedAValue && detail.CharactersRemoved,
            FellBackToServerIdentifier: clientSuppliedAValue && fellBack
        );

        return CacheIngestionOn(request.HttpContext, result);
    }

    /// <summary>
    /// This request's one ingestion result for a host whose <c>AppSettings</c> cannot be read at
    /// all, because validating them is what failed.
    /// </summary>
    /// <remarks>
    /// The decision lives here rather than at the two call sites that encounter it -
    /// <c>LoggingMiddleware</c> ingesting the request, and
    /// <c>ReportInvalidConfigurationMiddleware</c> reading the correlation ID for the 500 body it
    /// short-circuits with - which would otherwise each need a <c>catch</c> making this same
    /// policy choice, one policy in two places and free to drift apart.
    ///
    /// <see cref="Configuration.AppSettings.DefaultCorrelationIdMaxLength"/> stands in for the
    /// cap there is no validated value for, and the server-generated identifier still goes
    /// through the same <see cref="CorrelationIdNormalizer"/> as every other path, so this one
    /// cannot emit a differently-shaped value.
    /// <see cref="CorrelationIdIngestion.ClientSuppliedAValue"/> is false because no client value
    /// was considered at all: the header <i>name</i> lives in the configuration that failed to
    /// validate, so the <c>CorrelationIdModified</c> notice stays silent. The result is cached
    /// like any other, which is what makes the 500 body a client reads and the <c>TraceId</c> it
    /// searches the logs for one value rather than two that merely agree.
    ///
    /// What this mode does to a host, and why: <c>reference/adr-correlation-id-normalization.md</c>.
    /// </remarks>
    private static CorrelationIdIngestion IngestUnreadableConfiguration(HttpContext context) =>
        CacheIngestionOn(
            context,
            CorrelationIdIngestion.ForServerGeneratedIdentifier(
                CorrelationIdNormalizer.Normalize(
                    context.TraceIdentifier,
                    AppSettings.DefaultCorrelationIdMaxLength
                )
            )
        );

    /// <summary>
    /// Records <paramref name="ingestion"/> as this request's one ingestion result, returning what
    /// it stored so a caller can cache and return in a single expression.
    /// </summary>
    /// <remarks>
    /// Exists so that <see cref="CorrelationIdItemsKey"/> is written in exactly one place, and is
    /// private so that place stays inside this class - no middleware can write the key behind the
    /// ingestion point's back.
    /// </remarks>
    private static CorrelationIdIngestion CacheIngestionOn(
        HttpContext context,
        CorrelationIdIngestion ingestion
    )
    {
        context.Items[CorrelationIdItemsKey] = ingestion;
        return ingestion;
    }

    /// <summary>
    /// One request's correlation ID together with the derived facts about how it was reached.
    /// Carries no part of the client-supplied value beyond its length and its normalized form.
    /// </summary>
    /// <param name="TraceId">The normalized correlation ID every log event and error response body carries.</param>
    /// <param name="ClientSuppliedAValue">
    /// Whether the configured correlation header was present on the request with a non-empty value.
    /// </param>
    /// <param name="SuppliedLength">
    /// The length in UTF-16 code units of the client-supplied value, or zero when there was none.
    /// </param>
    /// <param name="Truncated">Whether the client-supplied value exceeded the configured length cap.</param>
    /// <param name="CharactersRemoved">
    /// Whether the allowlist removed at least one character from the client-supplied value.
    /// </param>
    /// <param name="FellBackToServerIdentifier">
    /// Whether the client-supplied value normalized to blank and was replaced in full by
    /// <see cref="HttpContext.TraceIdentifier"/>.
    /// </param>
    internal readonly record struct CorrelationIdIngestion(
        TraceId TraceId,
        bool ClientSuppliedAValue,
        int SuppliedLength,
        bool Truncated,
        bool CharactersRemoved,
        bool FellBackToServerIdentifier
    )
    {
        /// <summary>
        /// Whether the value the client sent is not the value the request is correlated by. False
        /// when no value was supplied, and false when the supplied value survived normalization
        /// unchanged - the two cases that must stay silent.
        /// </summary>
        public bool WasModified =>
            ClientSuppliedAValue && (Truncated || CharactersRemoved || FellBackToServerIdentifier);

        /// <summary>
        /// The ingestion result for a request whose correlation ID came from the server-generated
        /// trace identifier without any client-supplied value being considered. Lives here rather
        /// than at the call site so <c>AspNetCoreFrontend</c> remains the only production file that
        /// constructs a <see cref="Core.External.Model.TraceId"/>.
        /// </summary>
        /// <param name="normalized">The already-normalized server-generated identifier.</param>
        internal static CorrelationIdIngestion ForServerGeneratedIdentifier(string normalized) =>
            new(
                TraceId: new TraceId(normalized),
                ClientSuppliedAValue: false,
                SuppliedLength: 0,
                Truncated: false,
                CharactersRemoved: false,
                FellBackToServerIdentifier: false
            );
    }

    /// <summary>
    /// Extracts route qualifiers from the HttpRequest based on configured segments.
    /// Returns empty dictionary if no route qualifiers are configured.
    /// </summary>
    private static Dictionary<RouteQualifierName, RouteQualifierValue> ExtractRouteQualifiersFrom(
        HttpRequest request,
        IOptions<AppSettings> options
    )
    {
        string[] routeQualifierSegments = options.Value.GetRouteQualifierSegmentsArray();

        if (routeQualifierSegments.Length == 0)
        {
            return [];
        }

        Dictionary<RouteQualifierName, RouteQualifierValue> routeQualifiers = [];

        foreach (string segmentName in routeQualifierSegments)
        {
            if (
                request.RouteValues.TryGetValue(segmentName, out object? value) && value is string stringValue
            )
            {
                routeQualifiers[new RouteQualifierName(segmentName)] = new RouteQualifierValue(stringValue);
            }
        }

        return routeQualifiers;
    }

    /// <summary>
    /// Extracts the tenant identifier from the HttpRequest route values when multitenancy is enabled.
    /// Returns null if multitenancy is disabled or tenant is not found in route.
    /// </summary>
    private static string? ExtractTenantFrom(HttpRequest request, IOptions<AppSettings> appSettings)
    {
        if (!appSettings.Value.MultiTenancy)
        {
            return null;
        }

        if (request.RouteValues.TryGetValue("tenant", out object? value) && value is string tenant)
        {
            return tenant;
        }

        return null;
    }

    /// <summary>
    /// Converts an AspNetCore HttpRequest to a DMS FrontendRequest
    /// </summary>
    private static FrontendRequest FromRequest(
        HttpRequest httpRequest,
        string dmsPath,
        IOptions<AppSettings> appSettings,
        bool includeBody = false
    )
    {
        return new(
            Form: null,
            Headers: ExtractHeadersFrom(httpRequest),
            Path: $"/{dmsPath}",
            QueryString: httpRequest.QueryString.Value ?? string.Empty,
            TraceId: ExtractTraceIdFrom(httpRequest, appSettings),
            RouteQualifiers: ExtractRouteQualifiersFrom(httpRequest, appSettings),
            Tenant: ExtractTenantFrom(httpRequest, appSettings),
            BodyStream: includeBody ? httpRequest.Body : null,
            ResponseContentCoding: HttpMethods.IsGet(httpRequest.Method)
                ? ResolveResponseContentCoding(httpRequest.HttpContext)
                : ResponseContentCoding.Identity
        );
    }

    /// <summary>
    /// Uses the same registered provider as ASP.NET Core response compression to select the content
    /// coding that a successful JSON response will use. Absence of the service means compression is
    /// disabled. The provider is consulted again by the compression middleware when the body is
    /// written; negotiation is deterministic for the unchanged request headers.
    /// </summary>
    internal static ResponseContentCoding ResolveResponseContentCoding(HttpContext httpContext)
    {
        if (
            GetResponseCompressionProvider(httpContext) is not { } responseCompressionProvider
            || !responseCompressionProvider.CheckRequestAcceptsCompression(httpContext)
        )
        {
            return ResponseContentCoding.Identity;
        }

        if (
            responseCompressionProvider.GetCompressionProvider(httpContext)?.EncodingName
            is not { } encodingName
        )
        {
            return ResponseContentCoding.Identity;
        }

        if (string.Equals(encodingName, "br", StringComparison.OrdinalIgnoreCase))
        {
            return ResponseContentCoding.Brotli;
        }

        if (string.Equals(encodingName, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            return ResponseContentCoding.Gzip;
        }

        throw new InvalidOperationException(
            $"Response compression selected unsupported content coding '{encodingName}'. "
                + "Register a stable served-etag variant code before enabling this provider."
        );
    }

    private static IResponseCompressionProvider? GetResponseCompressionProvider(HttpContext httpContext)
    {
        if (httpContext.RequestServices is null)
        {
            return null;
        }

        return httpContext.RequestServices.GetService<IResponseCompressionProvider>();
    }

    /// <summary>
    /// Converts a DMS FrontendResponse to an AspNetCore IResult
    /// </summary>
    private static IResult ToResult(
        IFrontendResponse frontendResponse,
        HttpContext httpContext,
        string dmsPath,
        string? locationBaseUrl = null
    )
    {
        if (frontendResponse.LocationHeaderPath != null)
        {
            string urlBeforeDmsPath = locationBaseUrl
                ?? httpContext.Request.UrlWithPathSegment()[..^dmsPath.Length].TrimEnd('/');
            httpContext.Response.Headers.Append(
                "Location",
                $"{urlBeforeDmsPath}{frontendResponse.LocationHeaderPath}"
            );
        }
        foreach (var header in frontendResponse.Headers)
        {
            // The _etag is stored as an opaque, unquoted value in the JSON body; serve it on the
            // ETag response header as a quoted strong validator (RFC 9110 §8.8.3). Other headers pass
            // through verbatim. Normalize via TryParseHeaderValue to handle any pre-quoted values,
            // and skip empty values.
            if (string.Equals(header.Key, "etag", StringComparison.OrdinalIgnoreCase))
            {
                if (EtagValue.TryParseHeaderValue(header.Value, out var etagValue))
                {
                    httpContext.Response.Headers.Append(header.Key, EtagValue.ToHeaderValue(etagValue));
                }
            }
            else
            {
                httpContext.Response.Headers.Append(header.Key, header.Value);
            }
        }

        // Every data-plane GET's target selection depends on Use-Snapshot: a parsed true routes the
        // same URI to a different physical database, which can change the representation, its
        // validator, or the status itself - a missing snapshot answers 404 where the primary answers
        // 200. Declared for every GET emitted through this boundary, error statuses included, so a
        // cache never reuses a response across requests that differ on the selector.
        if (HttpMethods.IsGet(httpContext.Request.Method))
        {
            AppendVaryHeaderIfMissing(httpContext.Response, "Use-Snapshot");
        }

        // Successful resource GETs can vary by readable profile/media type. They can also vary by
        // content coding when response compression is enabled, including query responses whose item
        // etags carry the selected coding and 304 responses whose empty body bypasses compression
        // middleware. Declare both request selectors at the serving boundary so caches never reuse a
        // representation across incompatible Accept or Accept-Encoding values.
        if (
            HttpMethods.IsGet(httpContext.Request.Method)
            && frontendResponse.StatusCode is StatusCodes.Status200OK or StatusCodes.Status304NotModified
        )
        {
            AppendVaryHeaderIfMissing(httpContext.Response, "Accept");

            if (GetResponseCompressionProvider(httpContext) is not null)
            {
                AppendVaryHeaderIfMissing(httpContext.Response, "Accept-Encoding");
            }
        }

        return Results.Content(
            statusCode: frontendResponse.StatusCode,
            content: frontendResponse.Body == null
                ? null
                : JsonSerializer.Serialize(frontendResponse.Body, SharedSerializerOptions),
            contentType: frontendResponse.ContentType,
            contentEncoding: Encoding.UTF8
        );
    }

    private static void AppendVaryHeaderIfMissing(HttpResponse response, string fieldName)
    {
        if (
            !response
                .Headers.GetCommaSeparatedValues("Vary")
                .Contains(fieldName, StringComparer.OrdinalIgnoreCase)
        )
        {
            response.Headers.Append("Vary", fieldName);
        }
    }

    /// <summary>
    /// ASP.NET Core entry point for API POST requests to DMS
    /// </summary>
    /// <param name="httpContext">The HttpContext for the request</param>
    /// <param name="apiService">The injected DMS core facade</param>
    /// <param name="dmsPath">The portion of the request path relevant to DMS</param>
    /// <param name="appSettings">Application settings</param>
    public static async Task<IResult> Upsert(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.Upsert(
                FromRequest(httpContext.Request, dmsPath, appSettings, includeBody: true),
                httpContext.RequestAborted
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for all API GET by id requests to DMS
    /// </summary>
    public static async Task<IResult> Get(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.Get(
                FromRequest(httpContext.Request, dmsPath, appSettings),
                httpContext.RequestAborted
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for all API PUT requests to DMS, which are "by id"
    /// </summary>
    public static async Task<IResult> UpdateById(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.UpdateById(
                FromRequest(httpContext.Request, dmsPath, appSettings, includeBody: true),
                httpContext.RequestAborted
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for all API DELETE requests to DMS, which are "by id"
    /// </summary>
    public static async Task<IResult> DeleteById(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.DeleteById(
                FromRequest(httpContext.Request, dmsPath, appSettings),
                httpContext.RequestAborted
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for the token introspection request
    /// </summary>
    public static async Task<IResult> GetTokenInfo(
        HttpContext httpContext,
        IApiService apiService,
        IOptions<AppSettings> appSettings
    )
    {
        var isUrlEncodedForm =
            MediaTypeHeaderValue.TryParse(httpContext.Request.ContentType, out var mediaType)
            && mediaType.MediaType?.Equals(
                "application/x-www-form-urlencoded",
                StringComparison.OrdinalIgnoreCase
            ) == true;

        var request = FromRequest(httpContext.Request, string.Empty, appSettings) with
        {
            Form = isUrlEncodedForm ? await ExtractFormFrom(httpContext.Request) : null,
            TokenIntrospectionBody = isUrlEncodedForm ? null : await ExtractRawBodyFrom(httpContext.Request),
        };

        return ToResult(
            await apiService.GetTokenInfo(request, httpContext.RequestAborted),
            httpContext,
            string.Empty
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for the Change Queries availableChangeVersions request
    /// </summary>
    public static async Task<IResult> GetAvailableChangeVersions(
        HttpContext httpContext,
        IApiService apiService,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.GetAvailableChangeVersions(
                FromRequest(httpContext.Request, string.Empty, appSettings),
                httpContext.RequestAborted
            ),
            httpContext,
            string.Empty
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for resource-scoped Change Query tracked changes requests
    /// </summary>
    public static async Task<IResult> GetTrackedChanges(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.GetTrackedChanges(
                FromRequest(httpContext.Request, dmsPath, appSettings),
                httpContext.RequestAborted
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for data-route requests whose HTTP method is not one of the
    /// supported verbs. Core decides between 404 (unknown resource) and 405 (unsupported method),
    /// and ToResult carries Core's Allow header and content type to the response.
    /// </summary>
    public static async Task<IResult> MethodNotAllowed(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.MethodNotAllowed(
                FromRequest(httpContext.Request, dmsPath, appSettings),
                httpContext.Request.Method
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for tracked-change route requests (/deletes, /keyChanges) whose
    /// HTTP method is not one of the supported verbs. Goes through Core for the same reason the
    /// data-route entry point does: authentication, tenant validation and resource existence must
    /// all precede the 405.
    /// </summary>
    public static async Task<IResult> MethodNotAllowedForTrackedChange(
        HttpContext httpContext,
        IApiService apiService,
        string dmsPath,
        IOptions<AppSettings> appSettings
    )
    {
        return ToResult(
            await apiService.MethodNotAllowedForTrackedChange(
                FromRequest(httpContext.Request, dmsPath, appSettings),
                httpContext.Request.Method
            ),
            httpContext,
            dmsPath
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for one page of the education-organization projection:
    /// GET {prefix}/management/education-organizations
    /// </summary>
    /// <remarks>
    /// Every response is marked <c>Cache-Control: no-store</c>: a page carries one client's view of
    /// one data store and a cursor bound to it. <see cref="SecurityHeadersMiddleware"/> adds the same
    /// value only to non-success statuses, and only when none is present, so the assignment here
    /// leaves exactly one value on every status.
    /// </remarks>
    public static async Task<IResult> GetEducationOrganizationProjection(
        HttpContext httpContext,
        IApiService apiService,
        IOptions<AppSettings> appSettings
    )
    {
        string dmsPath = httpContext.Request.Path.ToUriComponent().TrimStart('/');

        FrontendRequest frontendRequest = FromRequest(httpContext.Request, dmsPath, appSettings);

        IFrontendResponse frontendResponse = await apiService.GetEducationOrganizationProjection(
            frontendRequest,
            httpContext.RequestAborted
        );

        httpContext.Response.Headers.CacheControl = "no-store";

        return ToResult(frontendResponse, httpContext, dmsPath);
    }

    /// <summary>
    /// The literal route segment every identity operation route is anchored on, emitted after the
    /// route-context prefix in the redacted route-template path (<see cref="BuildIdentityTemplatePath"/>).
    /// </summary>
    private const string IdentitiesRouteSegment = "/identity/v2/identities";

    /// <summary>
    /// The route parameter name for the identity get-by-id segment (IdentityEndpointModule) and the
    /// <see cref="Microsoft.AspNetCore.Mvc.FromRouteAttribute.Name"/> <see cref="IdentityGetById"/>
    /// binds from. Deliberately not "id": a configured route-qualifier segment (AppSettings:
    /// RouteQualifierSegments) can itself be named "id", and the qualifier prefix segments are built
    /// from that configured name (FixedRoutePattern), so a literal "id" here would make the identity
    /// route template repeat a parameter name and fail host start. Follows the
    /// "__metadataRouteQualifier{n}" precedent (MetadataRouteValidator) of a double-underscore name,
    /// and the frontend AppSettingsValidator refuses a configured qualifier with this name at startup.
    /// </summary>
    internal const string IdentityIdRouteParameterName = "__identityId";

    /// <summary>
    /// The route parameter name for the identity results-poll token segment (IdentityEndpointModule)
    /// and the <see cref="Microsoft.AspNetCore.Mvc.FromRouteAttribute.Name"/> <see cref="IdentityResults"/>
    /// binds from. See <see cref="IdentityIdRouteParameterName"/> for why this is not the literal
    /// "token".
    /// </summary>
    internal const string IdentityTokenRouteParameterName = "__identityToken";

    /// <summary>
    /// Converts an identity response to an IResult. Core's identity Location path already carries the
    /// tenant and route-qualifier segments (<see cref="BuildIdentityTemplatePath"/>), so only the
    /// origin and the PathBase go ahead of it, with the PathBase in the same spelling
    /// <see cref="ResolveMaxRequestLineSize"/> measures.
    /// </summary>
    private static IResult ToIdentityResult(IFrontendResponse frontendResponse, HttpContext httpContext)
    {
        HttpRequest request = httpContext.Request;
        return ToResult(
            frontendResponse,
            httpContext,
            dmsPath: string.Empty,
            locationBaseUrl: $"{request.Scheme}://{request.Host}{EscapeDecodedPath(request.PathBase)}"
        );
    }

    /// <summary>
    /// Escapes a decoded path for a URL, leaving the characters a path may legally carry (such as "+")
    /// as they are. <see cref="PathString.ToUriComponent"/> alone passes text that looks like a percent
    /// escape through unchanged, but in a decoded path a percent sign is always literal, so it is
    /// encoded as "%25" first.
    /// </summary>
    private static string EscapeDecodedPath(PathString decodedPath) =>
        new PathString(decodedPath.Value?.Replace("%", "%25")).ToUriComponent();

    /// <summary>
    /// The redacted route-template path carried on <see cref="FrontendRequest.Path"/>: the
    /// route-context prefix, the canonical lowercase <see cref="IdentitiesRouteSegment"/>, then the
    /// operation suffix, whose identifier segment is a placeholder so the identifier itself never
    /// reaches a log. The prefix is rebuilt from the bound tenant and route-qualifier values in
    /// configured route order (<see cref="FixedRoutePattern"/>), each escaped once with
    /// <see cref="EscapeDecodedPath"/> as its own path segment. The bound values are the decoded
    /// segments routing matched, so escaping each once gives the segment a client must send to reach
    /// the same route context: a literal percent sign is emitted as "%25" rather than left to be read
    /// as an escape, and a legal path character such as "+" is not expanded, which would spend
    /// request-line budget the client's own spelling does not. Core composes every identity Location
    /// (get-by-id and results poll) under this prefix and measures the request-line budget against it,
    /// so the URL checked is the URL emitted.
    /// </summary>
    private static string BuildIdentityTemplatePath(
        HttpRequest request,
        IOptions<AppSettings> appSettings,
        string operationSuffix
    )
    {
        List<string> routeContextParameterNames = [];
        if (appSettings.Value.MultiTenancy)
        {
            routeContextParameterNames.Add("tenant");
        }
        routeContextParameterNames.AddRange(appSettings.Value.GetRouteQualifierSegmentsArray());

        string prefix = string.Concat(
            routeContextParameterNames.Select(name =>
                // Constructed, not converted: PathString's implicit conversion from string unescapes.
                EscapeDecodedPath(new PathString($"/{BoundRouteContextValue(request, name)}"))
            )
        );
        return $"{prefix}{IdentitiesRouteSegment}{operationSuffix}";
    }

    /// <summary>
    /// The value routing bound to one tenant or route-qualifier segment of an identity route. Every
    /// identity route template carries each of these as a required parameter, so a matched request
    /// always has it; its absence is a host defect, not a client fault.
    /// </summary>
    private static string BoundRouteContextValue(HttpRequest request, string routeParameterName) =>
        request.RouteValues.TryGetValue(routeParameterName, out object? value) && value is string boundValue
            ? boundValue
            : throw new InvalidOperationException(
                $"The identity route did not bind its '{routeParameterName}' route-context segment."
            );

    /// <summary>
    /// The configured Kestrel request-line budget, read from the running server so Core can bound
    /// a composed poll path against the real deployment limit rather than a hard-coded guess, reduced
    /// by <see cref="HttpRequest.PathBase"/>'s escaped length. Core's composed-path arithmetic
    /// (<see cref="Identity.IdentityRequestTokenRule.Evaluate"/>) measures the prefix from
    /// <see cref="BuildIdentityTemplatePath"/>, which excludes PathBase, but the real request line the client
    /// sends - and the one Kestrel measures against <c>MaxRequestLineSize</c> - is the fully qualified
    /// path, PathBase included (<see cref="ToIdentityResult"/>;
    /// <c>UsePathBase</c> in Program.cs from <c>AppSettings:PathBase</c>). Shrinking the budget passed
    /// to Core here keeps its arithmetic describing the real request line without Core needing to know
    /// PathBase exists.
    /// </summary>
    private static int ResolveMaxRequestLineSize(
        HttpRequest httpRequest,
        IOptions<KestrelServerOptions> kestrelOptions
    ) => kestrelOptions.Value.Limits.MaxRequestLineSize - EscapeDecodedPath(httpRequest.PathBase).Length;

    /// <summary>
    /// Whether Kestrel limits the request by the total of its :method, :scheme, :authority and :path
    /// values, as it does for HTTP/2 and HTTP/3, rather than by an HTTP/1.1 request line.
    /// </summary>
    private static bool CountsOriginTowardRequestLineLimit(HttpRequest httpRequest) =>
        HttpProtocol.IsHttp2(httpRequest.Protocol) || HttpProtocol.IsHttp3(httpRequest.Protocol);

    /// <summary>
    /// The key under which <see cref="CaptureIncomingOriginLength"/> keeps its length on
    /// <see cref="HttpContext.Items"/>.
    /// </summary>
    private const string IncomingOriginLengthItemsKey =
        "EdFi.DataManagementService.Frontend.IncomingOriginLength";

    /// <summary>
    /// Records the length of the scheme and authority an HTTP/2 or HTTP/3 request arrived with. Must
    /// run before the forwarded-headers middleware, which replaces both with the public origin, while
    /// Kestrel applies its limit to the values the proxy sent. Only the length is kept.
    /// </summary>
    internal static void CaptureIncomingOriginLength(HttpContext httpContext)
    {
        if (CountsOriginTowardRequestLineLimit(httpContext.Request))
        {
            httpContext.Items[IncomingOriginLengthItemsKey] = OriginLength(httpContext.Request);
        }
    }

    /// <summary>
    /// The summed length of the request's current scheme and raw authority.
    /// </summary>
    private static int OriginLength(HttpRequest httpRequest) =>
        httpRequest.Scheme.Length + httpRequest.Headers.Host.ToString().Length;

    /// <summary>
    /// The budget correction for a get-by-id request that follows a create over HTTP/2 or HTTP/3. Core
    /// measures a path as an HTTP/1.1 request line, but for these protocols Kestrel holds the total of
    /// the :method, :scheme, :authority and :path values to <c>MaxRequestLineSize</c>. Swapping the
    /// overheads here leaves Core's arithmetic exact. Behind a proxy the scheme and authority are the
    /// captured incoming ones, on the expectation that the follow-up GET arrives the same way; without
    /// a capture the request still carries them. Zero for any other protocol.
    /// </summary>
    private static int CreateGetBudgetAdjustment(HttpRequest httpRequest)
    {
        if (!CountsOriginTowardRequestLineLimit(httpRequest))
        {
            return 0;
        }

        int originLength =
            httpRequest.HttpContext.Items[IncomingOriginLengthItemsKey] as int? ?? OriginLength(httpRequest);
        return "GET  HTTP/1.1\r\n".Length - (HttpMethods.Get.Length + originLength);
    }

    /// <summary>
    /// Converts an AspNetCore HttpRequest to a DMS FrontendRequest for one of the five identity
    /// operation entry points. The caller supplies the redacted route template as the path.
    /// </summary>
    private static FrontendRequest FromIdentityRequest(
        HttpRequest httpRequest,
        string path,
        IOptions<AppSettings> appSettings,
        IOptions<KestrelServerOptions> kestrelOptions,
        bool includeBody
    )
    {
        return new(
            Form: null,
            Headers: ExtractHeadersFrom(httpRequest),
            Path: path,
            QueryString: httpRequest.QueryString.Value ?? string.Empty,
            TraceId: ExtractTraceIdFrom(httpRequest, appSettings),
            RouteQualifiers: ExtractRouteQualifiersFrom(httpRequest, appSettings),
            Tenant: ExtractTenantFrom(httpRequest, appSettings),
            BodyStream: includeBody ? httpRequest.Body : null,
            ResponseContentCoding: HttpMethods.IsGet(httpRequest.Method)
                ? ResolveResponseContentCoding(httpRequest.HttpContext)
                : ResponseContentCoding.Identity,
            MaxRequestLineSize: ResolveMaxRequestLineSize(httpRequest, kestrelOptions)
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for the identity create request: POST /identity/v2/identities
    /// </summary>
    public static async Task<IResult> IdentityCreate(
        HttpContext httpContext,
        IApiService apiService,
        IOptions<AppSettings> appSettings,
        IOptions<KestrelServerOptions> kestrelOptions
    )
    {
        FrontendRequest frontendRequest = FromIdentityRequest(
            httpContext.Request,
            BuildIdentityTemplatePath(httpContext.Request, appSettings, string.Empty),
            appSettings,
            kestrelOptions,
            includeBody: true
        );
        frontendRequest = frontendRequest with
        {
            MaxRequestLineSize =
                frontendRequest.MaxRequestLineSize + CreateGetBudgetAdjustment(httpContext.Request),
        };

        IResult result = ToIdentityResult(
            await apiService.IdentityCreate(frontendRequest, httpContext.RequestAborted),
            httpContext
        );

        // An HTTP/1.0 request may carry no host, and without one there is no absolute URL to give.
        if (!httpContext.Request.Host.HasValue)
        {
            httpContext.Response.Headers.Remove("Location");
        }

        return result;
    }

    /// <summary>
    /// ASP.NET Core entry point for the identity get-by-id request: GET /identity/v2/identities/{id}.
    /// Also reached by GET /identity/v2/identities/results with id = "results", since that path has
    /// no further segment for the results-polling route to match.
    /// </summary>
    public static async Task<IResult> IdentityGetById(
        HttpContext httpContext,
        IApiService apiService,
        [FromRoute(Name = IdentityIdRouteParameterName)] string id,
        IOptions<AppSettings> appSettings,
        IOptions<KestrelServerOptions> kestrelOptions
    )
    {
        FrontendRequest frontendRequest = FromIdentityRequest(
            httpContext.Request,
            BuildIdentityTemplatePath(httpContext.Request, appSettings, "/{id}"),
            appSettings,
            kestrelOptions,
            includeBody: false
        );

        return ToIdentityResult(
            await apiService.IdentityGetById(frontendRequest, id, httpContext.RequestAborted),
            httpContext
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for the identity find request: POST /identity/v2/identities/find
    /// </summary>
    public static async Task<IResult> IdentityFind(
        HttpContext httpContext,
        IApiService apiService,
        IOptions<AppSettings> appSettings,
        IOptions<KestrelServerOptions> kestrelOptions
    )
    {
        FrontendRequest frontendRequest = FromIdentityRequest(
            httpContext.Request,
            BuildIdentityTemplatePath(httpContext.Request, appSettings, "/find"),
            appSettings,
            kestrelOptions,
            includeBody: true
        );

        return ToIdentityResult(
            await apiService.IdentityFind(frontendRequest, httpContext.RequestAborted),
            httpContext
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for the identity search request: POST /identity/v2/identities/search
    /// </summary>
    public static async Task<IResult> IdentitySearch(
        HttpContext httpContext,
        IApiService apiService,
        IOptions<AppSettings> appSettings,
        IOptions<KestrelServerOptions> kestrelOptions
    )
    {
        FrontendRequest frontendRequest = FromIdentityRequest(
            httpContext.Request,
            BuildIdentityTemplatePath(httpContext.Request, appSettings, "/search"),
            appSettings,
            kestrelOptions,
            includeBody: true
        );

        return ToIdentityResult(
            await apiService.IdentitySearch(frontendRequest, httpContext.RequestAborted),
            httpContext
        );
    }

    /// <summary>
    /// ASP.NET Core entry point for the identity asynchronous job results poll request:
    /// GET /identity/v2/identities/results/{token}
    /// </summary>
    public static async Task<IResult> IdentityResults(
        HttpContext httpContext,
        IApiService apiService,
        [FromRoute(Name = IdentityTokenRouteParameterName)] string token,
        IOptions<AppSettings> appSettings,
        IOptions<KestrelServerOptions> kestrelOptions
    )
    {
        FrontendRequest frontendRequest = FromIdentityRequest(
            httpContext.Request,
            BuildIdentityTemplatePath(httpContext.Request, appSettings, "/results/{token}"),
            appSettings,
            kestrelOptions,
            includeBody: false
        );

        return ToIdentityResult(
            await apiService.IdentityResults(frontendRequest, token, httpContext.RequestAborted),
            httpContext
        );
    }
}
