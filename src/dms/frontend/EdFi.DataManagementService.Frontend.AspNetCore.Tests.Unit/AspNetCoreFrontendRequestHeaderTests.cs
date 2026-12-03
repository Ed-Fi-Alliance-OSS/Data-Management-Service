// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using EdFi.DataManagementService.Core.External.Model;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;

namespace EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit;

[TestFixture]
[Parallelizable]
public class Given_AspNetCoreFrontend_Request_Header_Extraction
{
    private static readonly MethodInfo _extractHeadersFrom = typeof(AspNetCoreFrontend).GetMethod(
        "ExtractHeadersFrom",
        BindingFlags.NonPublic | BindingFlags.Static
    ) ?? throw new InvalidOperationException("Could not locate AspNetCoreFrontend.ExtractHeadersFrom.");

    private static Dictionary<string, string> ExtractHeaders(Action<HttpRequest> configureRequest)
    {
        var httpContext = new DefaultHttpContext();
        configureRequest(httpContext.Request);

        return (Dictionary<string, string>?)_extractHeadersFrom.Invoke(null, [httpContext.Request])
            ?? throw new InvalidOperationException("ExtractHeadersFrom returned null.");
    }

    [Test]
    public void It_preserves_an_explicit_empty_content_type()
    {
        // A blank Content-Type must survive extraction so core can reject it with 415 instead of
        // treating it as a missing header.
        var headers = ExtractHeaders(request => request.Headers["Content-Type"] = "");

        headers.Should().ContainKey("Content-Type");
        headers["Content-Type"].Should().BeEmpty();
    }

    [Test]
    public void It_preserves_an_explicit_whitespace_content_type()
    {
        var headers = ExtractHeaders(request => request.Headers["Content-Type"] = "   ");

        headers.Should().ContainKey("Content-Type");
        headers["Content-Type"].Should().Be("   ");
    }

    [Test]
    public void It_omits_a_missing_content_type()
    {
        // A genuinely absent header stays absent, leaving core's missing-header exemption intact.
        var headers = ExtractHeaders(_ => { });

        headers.Should().NotContainKey("Content-Type");
    }

    [Test]
    public void It_keeps_a_valid_content_type()
    {
        var headers = ExtractHeaders(request => request.Headers["Content-Type"] = "application/json");

        headers["Content-Type"].Should().Be("application/json");
    }

    [Test]
    public void It_preserves_an_explicit_empty_authorization_header()
    {
        // A blank Authorization must survive extraction so core classifies it as a malformed
        // header ("Invalid Authorization header.") rather than a missing one.
        var headers = ExtractHeaders(request => request.Headers["Authorization"] = "");

        headers.Should().ContainKey("Authorization");
        headers["Authorization"].Should().BeEmpty();
    }

    [Test]
    public void It_preserves_an_explicit_whitespace_authorization_header()
    {
        var headers = ExtractHeaders(request => request.Headers["Authorization"] = "   ");

        headers.Should().ContainKey("Authorization");
        headers["Authorization"].Should().Be("   ");
    }

    [Test]
    public void It_delivers_a_repeated_authorization_header_unreduced()
    {
        // A repeated Authorization header is unparseable per RFC 7235. Delivering the comma-joined
        // value lets core reject it as malformed ("Invalid Authorization header.") instead of
        // authenticating the first value.
        var headers = ExtractHeaders(request =>
            request.Headers["Authorization"] = new StringValues(["Bearer valid", "junk"])
        );

        headers["Authorization"].Should().Be("Bearer valid,junk");
    }

    [Test]
    public void It_delivers_a_repeated_authorization_header_with_a_blank_value_unreduced()
    {
        // A blank duplicate must survive the join (StringValues.ToString() would drop it),
        // otherwise a valid token sent alongside a blank Authorization line authenticates.
        var headers = ExtractHeaders(request =>
            request.Headers["Authorization"] = new StringValues(["Bearer valid", ""])
        );

        headers["Authorization"].Should().Be("Bearer valid,");
    }

    [Test]
    public void It_delivers_a_repeated_authorization_header_with_a_leading_blank_value_unreduced()
    {
        // Ordering matters: a blank first value must survive the join in position, so core sees
        // ",Bearer valid" (a fold artifact, rejected as malformed) rather than a lone valid token.
        var headers = ExtractHeaders(request =>
            request.Headers["Authorization"] = new StringValues(["", "Bearer valid"])
        );

        headers["Authorization"].Should().Be(",Bearer valid");
    }

    [Test]
    public void It_delivers_a_repeated_content_type_unreduced()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Content-Type"] = new StringValues(["application/json", "text/plain"])
        );

        headers["Content-Type"].Should().Be("application/json,text/plain");
    }

    [Test]
    public void It_delivers_a_multi_valued_if_none_match_header_unreduced()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["If-None-Match"] = new StringValues([
                "\"1-stale\"",
                "W/\"5-current\"",
                "\"6-other\"",
            ])
        );

        headers["If-None-Match"].Should().Be("\"1-stale\",W/\"5-current\",\"6-other\"");
    }

    [Test]
    public void It_omits_a_missing_authorization_header()
    {
        // A genuinely absent Authorization stays absent, so core reports it as missing rather
        // than malformed.
        var headers = ExtractHeaders(_ => { });

        headers.Should().NotContainKey("Authorization");
    }

    [Test]
    public void It_still_drops_other_blank_headers()
    {
        // Blank-value preservation is intentionally scoped to the headers core must distinguish
        // from missing (Content-Type, Authorization); blank values of other headers continue to
        // be dropped as before.
        var headers = ExtractHeaders(request => request.Headers["X-Custom"] = "");

        headers.Should().NotContainKey("X-Custom");
    }

    /// <summary>
    /// Use-Snapshot is deliberately not one of the headers preserved when explicitly sent, so a blank
    /// value never reaches core at all. Core therefore never has to distinguish a blank value from an
    /// absent header, and both mean "current data".
    /// </summary>
    [Test]
    public void It_drops_a_blank_use_snapshot_header()
    {
        var headers = ExtractHeaders(request => request.Headers["Use-Snapshot"] = "");

        headers.Should().NotContainKey("Use-Snapshot");
    }

    [Test]
    public void It_drops_a_whitespace_use_snapshot_header()
    {
        var headers = ExtractHeaders(request => request.Headers["Use-Snapshot"] = "   ");

        headers.Should().NotContainKey("Use-Snapshot");
    }

    [Test]
    public void It_keeps_a_use_snapshot_value_verbatim()
    {
        // Case and surrounding whitespace survive extraction; core is what interprets them.
        var headers = ExtractHeaders(request => request.Headers["Use-Snapshot"] = " TRUE ");

        headers["Use-Snapshot"].Should().Be(" TRUE ");
    }

    /// <summary>
    /// A repeated Use-Snapshot is reduced to its first non-blank value rather than comma-joined, so
    /// which value wins depends on the order the client sent them and never on a joined string that
    /// would parse as neither.
    /// </summary>
    [Test]
    public void It_reduces_a_repeated_use_snapshot_header_to_its_first_value()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Use-Snapshot"] = new StringValues(["false", "true"])
        );

        headers["Use-Snapshot"].Should().Be("false");
    }

    [Test]
    public void It_reduces_a_repeated_use_snapshot_header_with_true_first_to_true()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Use-Snapshot"] = new StringValues(["true", "false"])
        );

        headers["Use-Snapshot"].Should().Be("true");
    }

    [Test]
    public void It_skips_a_leading_blank_use_snapshot_value()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Use-Snapshot"] = new StringValues(["", "true"])
        );

        headers["Use-Snapshot"].Should().Be("true");
    }

    private const string RejectedReadable = "application/vnd.ed-fi.school.rejected.readable+json";
    private const string LoadedReadable = "application/vnd.ed-fi.school.loaded.readable+json";

    /// <summary>
    /// DMS forwards the first Accept value with the Ed-Fi profile prefix, searching repeated Accept
    /// fields in order and the comma-separated entries within each field in order. These tests
    /// verify that a standard type listed first, in a repeated Accept field or in one
    /// comma-separated field, does not hide a profile listed after it.
    /// </summary>
    [Test]
    public void It_forwards_the_profile_named_in_a_repeated_accept_header_after_a_standard_type()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = new StringValues(["application/json", RejectedReadable])
        );

        headers["Accept"].Should().Be(RejectedReadable);
    }

    [Test]
    public void It_forwards_the_profile_named_in_a_comma_separated_accept_header_after_a_standard_type()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = $"application/json, {RejectedReadable}"
        );

        headers["Accept"].Should().Be(RejectedReadable);
    }

    [Test]
    public void It_forwards_the_first_of_several_profiles_named_in_accept()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = new StringValues([$"text/plain, {RejectedReadable}", LoadedReadable])
        );

        headers["Accept"].Should().Be(RejectedReadable);
    }

    [Test]
    public void It_keeps_a_quoted_parameter_containing_a_comma_in_one_accept_value()
    {
        // The quoted parameter holds a comma and a profile-looking string; neither is a value of
        // its own, so the profile after it is the first one named.
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = $"application/json; note=\"x, {LoadedReadable}\", {RejectedReadable}"
        );

        headers["Accept"].Should().Be(RejectedReadable);
    }

    [Test]
    public void It_forwards_a_malformed_first_profile_candidate_instead_of_a_later_profile()
    {
        // Core rejects the malformed candidate with 400; a later valid profile must not replace it.
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] =
                $"application/json, application/vnd.ed-fi.school.readable+json, {LoadedReadable}"
        );

        headers["Accept"].Should().Be("application/vnd.ed-fi.school.readable+json");
    }

    /// <summary>
    /// A profile with quality zero is not acceptable (RFC 9110 §12.4.2): the search skips it, and
    /// no Accept value core would read as naming it is forwarded.
    /// </summary>
    [Test]
    public void It_keeps_standard_json_when_the_only_profile_after_it_has_quality_zero()
    {
        string accept = $"application/json, {RejectedReadable};q=0";
        var headers = ExtractHeaders(request => request.Headers["Accept"] = accept);

        headers["Accept"].Should().Be(accept);
    }

    [TestCase("q=0")]
    [TestCase("Q=0.000")]
    [TestCase(" q = 0.0 ")]
    public void It_drops_an_accept_header_whose_sole_profile_has_quality_zero(string quality)
    {
        var headers = ExtractHeaders(request => request.Headers["Accept"] = $"{RejectedReadable};{quality}");

        headers.Should().NotContainKey("Accept");
    }

    [Test]
    public void It_drops_an_accept_header_that_begins_with_a_profile_with_quality_zero()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = new StringValues([$"{RejectedReadable};q=0", "application/json"])
        );

        headers.Should().NotContainKey("Accept");
    }

    [Test]
    public void It_forwards_a_later_profile_after_one_with_quality_zero()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = new StringValues([
                $"application/json, {RejectedReadable};Q=0.000",
                LoadedReadable,
            ])
        );

        headers["Accept"].Should().Be(LoadedReadable);
    }

    [TestCase("")]
    [TestCase(";q=1")]
    [TestCase(";q=0.001")]
    public void It_forwards_the_first_profile_with_positive_or_omitted_quality(string quality)
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = $"application/json, {RejectedReadable}{quality}, {LoadedReadable};q=1"
        );

        headers["Accept"].Should().Be($"{RejectedReadable}{quality}");
    }

    [Test]
    public void It_reduces_an_accept_header_naming_no_profile_to_its_first_value()
    {
        var headers = ExtractHeaders(request =>
            request.Headers["Accept"] = new StringValues(["", "application/json, text/plain", "*/*"])
        );

        headers["Accept"].Should().Be("application/json, text/plain");
    }

    [TestCase("gzip", ResponseContentCoding.Gzip)]
    [TestCase("br", ResponseContentCoding.Brotli)]
    [TestCase("identity", ResponseContentCoding.Identity)]
    [TestCase("gzip;q=0, br", ResponseContentCoding.Brotli)]
    public void It_uses_the_registered_response_compression_provider_to_select_content_coding(
        string acceptEncoding,
        ResponseContentCoding expectedContentCoding
    )
    {
        var responseCompressionProvider = A.Fake<IResponseCompressionProvider>();
        A.CallTo(() => responseCompressionProvider.CheckRequestAcceptsCompression(A<HttpContext>._))
            .Returns(true);

        if (expectedContentCoding is ResponseContentCoding.Identity)
        {
            A.CallTo(() => responseCompressionProvider.GetCompressionProvider(A<HttpContext>._))
                .Returns(null);
        }
        else
        {
            string encodingName = expectedContentCoding is ResponseContentCoding.Brotli ? "br" : "gzip";
            var compressionProvider = CompressionProvider(encodingName);
            A.CallTo(() => responseCompressionProvider.GetCompressionProvider(A<HttpContext>._))
                .Returns(compressionProvider);
        }

        var services = new ServiceCollection()
            .AddSingleton(responseCompressionProvider)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Request.Headers.AcceptEncoding = acceptEncoding;

        AspNetCoreFrontend.ResolveResponseContentCoding(httpContext).Should().Be(expectedContentCoding);
    }

    [Test]
    public void It_selects_identity_when_response_compression_is_not_registered()
    {
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };
        httpContext.Request.Headers.AcceptEncoding = "gzip";

        AspNetCoreFrontend
            .ResolveResponseContentCoding(httpContext)
            .Should()
            .Be(ResponseContentCoding.Identity);
    }

    private static ICompressionProvider CompressionProvider(string encodingName)
    {
        var compressionProvider = A.Fake<ICompressionProvider>();
        A.CallTo(() => compressionProvider.EncodingName).Returns(encodingName);
        return compressionProvider;
    }
}
