// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Tests.Unit.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using static EdFi.DataManagementService.Core.Tests.Unit.TestHelper;

namespace EdFi.DataManagementService.Core.Tests.Unit.Middleware;

[TestFixture]
[Parallelizable]
public class ParseBodyMiddlewareTests
{
    private const string ProblemJson = "application/problem+json";

    internal static IPipelineStep Middleware()
    {
        return new ParseBodyMiddleware(NullLogger.Instance, StringComparer.OrdinalIgnoreCase);
    }

    internal static IPipelineStep ProblemJsonMiddleware()
    {
        return new ParseBodyMiddleware(
            NullLogger.Instance,
            StringComparer.Ordinal,
            errorContentType: ProblemJson
        );
    }

    private static RequestInfo RequestFor(
        string? json,
        string path = "ed-fi/schools",
        string traceId = "traceId"
    ) =>
        new(
            new FrontendRequest(
                Path: path,
                BodyStream: JsonBodyStream(json),
                Form: null,
                Headers: [],
                QueryString: string.Empty,
                TraceId: new TraceId(traceId),
                RouteQualifiers: []
            ),
            RequestMethod.POST,
            No.ServiceProvider
        );

    [TestFixture]
    public class Given_A_Stream_Body : ParseBodyMiddlewareTests
    {
        [Test]
        public async Task It_keeps_submitted_text_in_a_syntax_diagnostic_out_of_the_log()
        {
            using var stream = new MemoryStream("""{"value":falPRIVATE}"""u8.ToArray());
            var requestInfo = No.RequestInfo();
            requestInfo.FrontendRequest = requestInfo.FrontendRequest with { BodyStream = stream };
            var logger = new RecordingLogger();

            await new ParseBodyMiddleware(logger, StringComparer.OrdinalIgnoreCase).Execute(
                requestInfo,
                NullNext
            );

            requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            requestInfo.FrontendResponse.Body!["validationErrors"]!["$."]![0]!
                .GetValue<string>()
                .Should()
                .Contain("PRIVATE");
            logger.Records.Should().OnlyContain(r => !r.Message.Contains("PRIVATE"));
            logger.Records.Where(r => r.Exception is not null).Should().BeEmpty();
        }

        [Test]
        public async Task It_returns_the_empty_body_error_for_json_null()
        {
            using var stream = new MemoryStream("null"u8.ToArray());
            var requestInfo = No.RequestInfo();
            requestInfo.FrontendRequest = requestInfo.FrontendRequest with { BodyStream = stream };

            await Middleware()
                .Execute(requestInfo, () => throw new AssertionException("Empty body continued"));

            stream.Position.Should().Be(stream.Length);
            requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            requestInfo.FrontendResponse.Body!["errors"]![0]!
                .GetValue<string>()
                .Should()
                .Be("A non-empty request body is required.");
        }

        [Test]
        public async Task It_requires_a_stream_even_if_token_introspection_text_is_present()
        {
            var requestInfo = RequestFor(null);
            requestInfo.FrontendRequest = requestInfo.FrontendRequest with { TokenIntrospectionBody = "{}" };

            await Middleware().Execute(requestInfo, NullNext);

            requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            requestInfo.FrontendResponse.Body!["errors"]![0]!
                .GetValue<string>()
                .Should()
                .Be("A non-empty request body is required.");
        }

        [Test]
        public async Task It_propagates_request_cancellation()
        {
            using var source = new CancellationTokenSource();
            using var stream = new MemoryStream("{}"u8.ToArray());
            var requestInfo = No.RequestInfo();
            requestInfo.FrontendRequest = requestInfo.FrontendRequest with { BodyStream = stream };
            requestInfo.RequestCancellationToken = source.Token;
            await source.CancelAsync();

            Func<Task> act = () => Middleware().Execute(requestInfo, NullNext);

            (await act.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should()
                .Be(source.Token);
            requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Post_Request_With_Null_Body : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor(null);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_has_a_response()
        {
            _requestInfo?.FrontendResponse.Should().NotBe(No.FrontendResponse);
        }

        [Test]
        public void It_returns_status_400()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_returns_application_json()
        {
            _requestInfo.FrontendResponse.ContentType.Should().Be("application/json");
        }

        [Test]
        public void It_returns_error_message_body()
        {
            _requestInfo
                .FrontendResponse.Body?.ToJsonString()
                .Should()
                .Contain("A non-empty request body is required");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Post_Request_With_Empty_Body : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor("");
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_has_a_response()
        {
            _requestInfo?.FrontendResponse.Should().NotBe(No.FrontendResponse);
        }

        [Test]
        public void It_returns_status_400()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_returns_application_json()
        {
            _requestInfo.FrontendResponse.ContentType.Should().Be("application/json");
        }

        [Test]
        public void It_returns_error_message_body()
        {
            _requestInfo
                .FrontendResponse.Body?.ToJsonString()
                .Should()
                .Contain("A non-empty request body is required");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Post_Request_With_Whitespace_Only_Body : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor(" \r\n\t ");
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_returns_status_400()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_returns_application_json()
        {
            _requestInfo.FrontendResponse.ContentType.Should().Be("application/json");
        }

        [Test]
        public void It_returns_error_message_body()
        {
            _requestInfo
                .FrontendResponse.Body?.ToJsonString()
                .Should()
                .Contain("A non-empty request body is required");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Post_Request_With_Invalid_Json : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor("""{ "id":"value" "name":"firstname"}""", traceId: "correlation-id");
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_has_a_response()
        {
            _requestInfo?.FrontendResponse.Should().NotBe(No.FrontendResponse);
        }

        [Test]
        public void It_returns_status_400()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_returns_application_json()
        {
            _requestInfo.FrontendResponse.ContentType.Should().Be("application/json");
        }

        [Test]
        public void It_returns_error_message_body()
        {
            var problem = _requestInfo.FrontendResponse.Body!;
            problem["detail"]!.GetValue<string>().Should().Contain("Data validation failed.");
            problem["validationErrors"]!["$."]![0]!
                .GetValue<string>()
                .Should()
                .Contain("invalid after a value");
            problem["correlationId"]!.GetValue<string>().Should().Be("correlation-id");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Post_Request_With_Valid_Json : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor("""{"id":"value","name":"firstname"}""");
            await Middleware()
                .Execute(_requestInfo, () =>
                {
                    _nextWasCalled = true;
                    return Task.CompletedTask;
                });
        }

        [Test]
        public void It_sets_the_parsed_body()
        {
            _requestInfo.ParsedBody.ToJsonString().Should().Be("""{"id":"value","name":"firstname"}""");
        }

        [Test]
        public void It_continues_the_pipeline()
        {
            _nextWasCalled.Should().BeTrue();
        }

        [Test]
        public void It_does_not_set_an_error_response()
        {
            _requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Downstream_Step_Throws : ParseBodyMiddlewareTests
    {
        private const string DownstreamMessage =
            "Transaction (Process ID 112) was deadlocked on lock resources with another process "
            + "and has been chosen as the deadlock victim. Rerun the transaction.";

        private static Func<Task> ThrowingNext =>
            () => throw new InvalidOperationException(DownstreamMessage);

        [Test]
        public async Task It_propagates_the_exception_after_parsing_the_stream()
        {
            var requestInfo = RequestFor("""{"schoolId":1}""");

            Func<Task> act = () => Middleware().Execute(requestInfo, ThrowingNext);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(DownstreamMessage);
            requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
        }
    }

    [TestFixture("""{ "id":"value" "name":"firstname"}""")]
    [TestFixture((string?)null)]
    [TestFixture("")]
    [TestFixture(" \r\n\t ")]
    [Parallelizable]
    public class Given_The_Problem_Json_Option_And_A_Rejected_Body(string? json) : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private RequestInfo _defaultRequestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor(json, "identities");
            await ProblemJsonMiddleware()
                .Execute(_requestInfo, () =>
                {
                    _nextWasCalled = true;
                    return Task.CompletedTask;
                });

            _defaultRequestInfo = RequestFor(json, "identities");
            await Middleware().Execute(_defaultRequestInfo, NullNext);
        }

        [Test]
        public void It_returns_status_400()
        {
            _requestInfo.FrontendResponse.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_returns_application_problem_json()
        {
            _requestInfo.FrontendResponse.ContentType.Should().Be(ProblemJson);
        }

        [Test]
        public void It_returns_the_body_a_default_instance_returns()
        {
            _defaultRequestInfo.FrontendResponse.Body.Should().NotBeNull();
            _requestInfo
                .FrontendResponse.Body!.ToJsonString()
                .Should()
                .Be(_defaultRequestInfo.FrontendResponse.Body!.ToJsonString());
        }

        [Test]
        public void It_does_not_continue_the_pipeline()
        {
            _nextWasCalled.Should().BeFalse();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_The_Problem_Json_Option_And_A_Valid_Body : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor("""{"LastSurname":"Rivera"}""", "identities");
            await ProblemJsonMiddleware()
                .Execute(_requestInfo, () =>
                {
                    _nextWasCalled = true;
                    return Task.CompletedTask;
                });
        }

        [Test]
        public void It_sets_the_parsed_body()
        {
            _requestInfo.ParsedBody.ToJsonString().Should().Be("""{"LastSurname":"Rivera"}""");
        }

        [Test]
        public void It_continues_the_pipeline()
        {
            _nextWasCalled.Should().BeTrue();
        }

        [Test]
        public void It_does_not_set_an_error_response()
        {
            _requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
        }
    }

    [TestFixture("""{"name":"\uD800"}""", "$.name")]
    [TestFixture("""{"name":"\uDC00"}""", "$.name")]
    [TestFixture("""{"name":"\uD800A"}""", "$.name")]
    [TestFixture("""{"address":{"city":"\uD800"}}""", "$.address.city")]
    [TestFixture("""{"addresses":[{"city":"ok"},{"city":"\uD800"}]}""", "$.addresses[1].city")]
    [TestFixture("""{"first":"\uD800","second":"\uDC00"}""", "$.first")]
    [Parallelizable]
    public class Given_A_Body_With_An_Unpaired_Surrogate_String_Value(string body, string expectedPath)
        : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor(body);
            await Middleware()
                .Execute(_requestInfo, () =>
                {
                    _nextWasCalled = true;
                    return Task.CompletedTask;
                });
        }

        [Test]
        public void It_returns_the_malformed_body_400()
        {
            _requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            _requestInfo.FrontendResponse.Body!["validationErrors"]!["$."]!
                .AsArray()
                .Should()
                .ContainSingle();
        }

        [Test]
        public void It_names_the_first_offending_string()
        {
            var message = _requestInfo.FrontendResponse.Body!["validationErrors"]!["$."]![
                0
            ]!.GetValue<string>();
            message.Should().EndWith($" Path: {expectedPath}");
        }

        [Test]
        public void It_does_not_continue_the_pipeline()
        {
            _nextWasCalled.Should().BeFalse();
        }
    }

    // The path in the malformed-string message is built from client property names, so a name holding
    // CR/LF must reach the log sanitized while the client response keeps the path as is.
    [TestFixture]
    [Parallelizable]
    public class Given_A_Malformed_String_Value_Under_A_Property_Name_With_Control_Characters
        : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private RecordingLogger _logger = new();

        [SetUp]
        public async Task Setup()
        {
            _logger = new RecordingLogger();
            _requestInfo = RequestFor("""{"a\r\nFORGED":"\uD800"}""");
            await new ParseBodyMiddleware(_logger, StringComparer.OrdinalIgnoreCase).Execute(
                _requestInfo,
                () => Task.CompletedTask
            );
        }

        private LogRecord MalformedStringRecord() =>
            _logger.Records.Single(record => record.Properties.ContainsKey("Detail"));

        [Test]
        public void It_does_not_attach_the_exception_to_the_log_record()
        {
            MalformedStringRecord().Exception.Should().BeNull();
        }

        [Test]
        public void It_logs_the_path_without_control_characters()
        {
            string message = MalformedStringRecord().Message;
            message.Should().NotContain("\r").And.NotContain("\n");
            message.Should().Contain("Path: $['aFORGED']");
        }

        [Test]
        public void It_keeps_the_unsanitized_path_in_the_response()
        {
            _requestInfo.FrontendResponse.Body!["validationErrors"]!["$."]![0]!
                .GetValue<string>()
                .Should()
                .EndWith(" Path: $['a\r\nFORGED']");
        }
    }

    [TestFixture("""{"outer":{"\uD800":1}}""", "$.outer")]
    [TestFixture("""{"\uD800":1}""", "$")]
    [TestFixture("""{"items":[{"id":1,"\uD800":1}]}""", "$.items[0]")]
    [TestFixture("""{"items":[{"ref":{"a":1},"\uD800":1}]}""", "$.items[0]")]
    [TestFixture("""{"items":[{"id":1},{"id":2,"\uD800":1}]}""", "$.items[1]")]
    // The malformed name comes before a duplicate key in its parent, so walking the parent first would
    // throw ArgumentException instead.
    [TestFixture("""{"outer":{"\uD800":1},"x":1,"x":2}""", "$.outer")]
    [Parallelizable]
    public class Given_A_Core_Parsed_Body_With_A_Malformed_Property_Name(string body, string expectedPath)
        : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor(body);
            await Middleware()
                .Execute(_requestInfo, () =>
                {
                    _nextWasCalled = true;
                    return Task.CompletedTask;
                });
        }

        [Test]
        public void It_returns_the_malformed_body_400_naming_the_containing_object()
        {
            _requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            _requestInfo.FrontendResponse.Body!["validationErrors"]!["$."]![0]!
                .GetValue<string>()
                .Should()
                .EndWith($" Path: {expectedPath}");
        }

        [Test]
        public void It_does_not_continue_the_pipeline()
        {
            _nextWasCalled.Should().BeFalse();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Body_With_Valid_Surrogate_Pairs_And_Non_Ascii_Text : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor("""{"name":"😀","city":"École","tags":["Ünïcødé","é"]}""");
            await Middleware()
                .Execute(_requestInfo, () =>
                {
                    _nextWasCalled = true;
                    return Task.CompletedTask;
                });
        }

        [Test]
        public void It_continues_the_pipeline()
        {
            _nextWasCalled.Should().BeTrue();
        }

        [Test]
        public void It_does_not_set_an_error_response()
        {
            _requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
        }
    }

    /// <summary>
    /// Duplicate detection runs after this step, and enumerating an object with a duplicate key throws, so
    /// a body with a duplicate must reach DuplicatePropertiesMiddleware untouched and get its 400.
    /// </summary>
    [TestFixture("""{"a":1,"a":2}""", "$.a")]
    [TestFixture("""{"outer":{"a":1,"a":2}}""", "$.outer.a")]
    [TestFixture("""{"a":"\uD800","a":2}""", "$.a")]
    [Parallelizable]
    public class Given_A_Body_With_A_Duplicate_Property_Followed_By_Duplicate_Detection(
        string body,
        string duplicatePath
    ) : ParseBodyMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextWasCalled;

        [SetUp]
        public async Task Setup()
        {
            _requestInfo = RequestFor(body);
            var duplicateDetection = DuplicatePropertiesMiddlewareTest.Middleware();
            await Middleware()
                .Execute(_requestInfo, () =>
                    duplicateDetection.Execute(_requestInfo, () =>
                    {
                        _nextWasCalled = true;
                        return Task.CompletedTask;
                    })
                );
        }

        [Test]
        public void It_returns_the_duplicate_property_400_at_its_path()
        {
            _requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            _requestInfo.FrontendResponse.Body!["validationErrors"]![duplicatePath]![0]!
                .GetValue<string>()
                .Should()
                .Be("An item with the same key has already been added.");
        }

        [Test]
        public void It_does_not_continue_the_pipeline()
        {
            _nextWasCalled.Should().BeFalse();
        }
    }
}
