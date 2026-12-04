// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Interface;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Frontend.AspNetCore.Configuration;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit;

[TestFixture]
[Parallelizable]
public class Given_AspNetCoreFrontend_Request_Body
{
    private static IOptions<AppSettings> AppSettings() =>
        Options.Create(
            new AppSettings
            {
                AuthenticationService = "test",
                Datastore = "postgresql",
                CorrelationIdHeader = "X-Correlation-ID",
            }
        );

    private static DefaultHttpContext CreateHttpContext(string body, string? contentType = null)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        return CreateHttpContext(bodyBytes, contentType);
    }

    private static DefaultHttpContext CreateHttpContext(byte[] bodyBytes, string? contentType = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(bodyBytes);
        httpContext.Request.ContentLength = bodyBytes.Length;
        httpContext.Request.ContentType = contentType;
        return httpContext;
    }

    private static IApiService CreateApiServiceForTokenInfo(Action<FrontendRequest> captureRequest)
    {
        var apiService = A.Fake<IApiService>();
        A.CallTo(() => apiService.GetTokenInfo(A<FrontendRequest>._, A<CancellationToken>._))
            .Invokes(call => captureRequest(call.GetArgument<FrontendRequest>(0)!))
            .Returns(Task.FromResult<IFrontendResponse>(new FrontendResponse(200, null, [])));

        return apiService;
    }

    [TestCase("POST", "ed-fi/schools")]
    [TestCase("PUT", "ed-fi/schools/id")]
    [TestCase("POST", "ed-fi/gradeLevelDescriptors")]
    [TestCase("PUT", "ed-fi/gradeLevelDescriptors/id")]
    public async Task It_forwards_the_original_unread_stream_and_request_aborted_token(
        string method,
        string path
    )
    {
        byte[] bytes = [.. Encoding.UTF8.Preamble, .. """{"schoolId":1,"SchoolId":2,}"""u8];
        var context = CreateHttpContext(bytes, "application/json");
        context.Request.Method = method;
        using var aborted = new CancellationTokenSource();
        context.RequestAborted = aborted.Token;

        var api = A.Fake<IApiService>();
        var writeCall =
            method == "POST"
                ? A.CallTo(() => api.Upsert(A<FrontendRequest>._, A<CancellationToken>._))
                : A.CallTo(() => api.UpdateById(A<FrontendRequest>._, A<CancellationToken>._));
        writeCall.ReturnsLazily(
            async (FrontendRequest request, CancellationToken token) =>
            {
                token.Should().Be(aborted.Token);
                request.TokenIntrospectionBody.Should().BeNull();
                request.BodyStream.Should().BeSameAs(context.Request.Body);
                using var received = new MemoryStream();
                await request.BodyStream!.CopyToAsync(received, token);
                received.ToArray().Should().Equal(bytes);
                return (IFrontendResponse)new FrontendResponse(200, null, []);
            }
        );

        if (method == "POST")
        {
            await AspNetCoreFrontend.Upsert(context, api, path, AppSettings());
        }
        else
        {
            await AspNetCoreFrontend.UpdateById(context, api, path, AppSettings());
        }
        writeCall.MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task It_keeps_form_url_encoded_bodies_out_of_the_json_parse_path()
    {
        FrontendRequest? capturedRequest = null;
        var httpContext = CreateHttpContext(
            "token=a%2Bb&token_type_hint=access_token",
            "application/x-www-form-urlencoded"
        );
        var apiService = CreateApiServiceForTokenInfo(request => capturedRequest = request);

        await AspNetCoreFrontend.GetTokenInfo(httpContext, apiService, AppSettings());

        capturedRequest.Should().NotBeNull();
        capturedRequest!.TokenIntrospectionBody.Should().BeNull();
        capturedRequest.BodyStream.Should().BeNull();
        capturedRequest.Form.Should().Contain("token", "a+b");
    }

    [Test]
    public async Task It_keeps_token_info_json_bodies_as_raw_body_strings()
    {
        FrontendRequest? capturedRequest = null;
        const string body = """{ "Token":"abc" }""";
        var httpContext = CreateHttpContext(body, "application/json");
        var apiService = CreateApiServiceForTokenInfo(request => capturedRequest = request);

        await AspNetCoreFrontend.GetTokenInfo(httpContext, apiService, AppSettings());

        capturedRequest.Should().NotBeNull();
        capturedRequest!.TokenIntrospectionBody.Should().Be(body);
        capturedRequest.BodyStream.Should().BeNull();
        capturedRequest.Form.Should().BeNull();
    }

    [Test]
    public async Task It_passes_the_http_context_request_aborted_token_to_delete_by_id()
    {
        CancellationToken? capturedCancellationToken = null;
        var httpContext = CreateHttpContext(string.Empty);
        using var cancellationTokenSource = new CancellationTokenSource();
        httpContext.RequestAborted = cancellationTokenSource.Token;
        var apiService = A.Fake<IApiService>();
        A.CallTo(() => apiService.DeleteById(A<FrontendRequest>._, A<CancellationToken>._))
            .Invokes(call => capturedCancellationToken = call.GetArgument<CancellationToken>(1))
            .Returns(Task.FromResult<IFrontendResponse>(new FrontendResponse(204, null, [])));

        await AspNetCoreFrontend.DeleteById(httpContext, apiService, "ed-fi/schools", AppSettings());

        capturedCancellationToken.Should().Be(cancellationTokenSource.Token);
    }

    [Test]
    public async Task It_passes_the_http_context_request_aborted_token_to_get_token_info()
    {
        CancellationToken? capturedCancellationToken = null;
        var httpContext = CreateHttpContext("""{ "Token":"abc" }""", "application/json");
        using var cancellationTokenSource = new CancellationTokenSource();
        httpContext.RequestAborted = cancellationTokenSource.Token;
        var apiService = A.Fake<IApiService>();
        A.CallTo(() => apiService.GetTokenInfo(A<FrontendRequest>._, A<CancellationToken>._))
            .Invokes(call => capturedCancellationToken = call.GetArgument<CancellationToken>(1))
            .Returns(Task.FromResult<IFrontendResponse>(new FrontendResponse(200, null, [])));

        await AspNetCoreFrontend.GetTokenInfo(httpContext, apiService, AppSettings());

        capturedCancellationToken.Should().Be(cancellationTokenSource.Token);
    }
}
