// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;
using static EdFi.DataManagementService.Core.Response.FailureResponse;

namespace EdFi.DataManagementService.Core.Middleware;

/// <summary>
/// Parses the request body and records the first duplicate for DuplicatePropertiesMiddleware.
/// </summary>
internal class ParseBodyMiddleware(
    ILogger logger,
    StringComparer propertyNameComparer,
    string errorContentType = "application/json"
) : IPipelineStep
{
    private const int MaxLoggedMalformedStringLength = 256;

    public async Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        var request = requestInfo.FrontendRequest;
        logger.LogDebug("Entering ParseBodyMiddleware - {TraceId}", request.TraceId.Value);

        JsonBodyReadResult result;
        try
        {
            result = request.BodyStream is { } stream
                ? await JsonBodyReader.ReadAsync(
                    stream,
                    propertyNameComparer,
                    requestInfo.RequestCancellationToken
                )
                : ReadLegacyBody(request);
        }
        catch (IOException ex)
        {
            requestInfo.BodyReadException = ex;
            throw;
        }

        if (result.ParseErrorMessage is { } error)
        {
            if (result.HasMalformedString)
            {
                logger.LogDebug(
                    "The request body contains a malformed string - {TraceId} - {Detail}",
                    request.TraceId.Value,
                    LoggingSanitizer.SanitizeFreeTextForLogging(error, MaxLoggedMalformedStringLength)
                );
            }
            else
            {
                // Syntax diagnostics can quote the submitted text. Return them only to the caller.
                logger.LogDebug(
                    "Unable to parse the request body as JSON - {TraceId}",
                    request.TraceId.Value
                );
            }

            requestInfo.FrontendResponse = new FrontendResponse(
                StatusCode: 400,
                Body: ForDataValidation(
                    "Data validation failed. See 'validationErrors' for details.",
                    request.TraceId,
                    new Dictionary<string, string[]> { ["$."] = [error] },
                    []
                ),
                Headers: [],
                ContentType: errorContentType
            );
            return;
        }

        if (result.ParsedBody is null)
        {
            requestInfo.FrontendResponse = new FrontendResponse(
                StatusCode: 400,
                Body: ForBadRequest(
                    "The request could not be processed. See 'errors' for details.",
                    request.TraceId,
                    [],
                    ["A non-empty request body is required."]
                ),
                Headers: [],
                ContentType: errorContentType
            );
            return;
        }

        requestInfo.ParsedBody = result.ParsedBody;
        requestInfo.DuplicatePropertyPath = result.DuplicatePropertyPath;
        await next();
    }

    // Used until the remaining direct Core callers forward streams.
    private JsonBodyReadResult ReadLegacyBody(FrontendRequest request)
    {
        if (request.BodyParseErrorMessage is not null)
        {
            return new(null, ParseErrorMessage: request.BodyParseErrorMessage);
        }

        if (request.ParsedBody is null)
        {
            return request.Body is null
                ? default
                : JsonBodyReader.Parse(Encoding.UTF8.GetBytes(request.Body), propertyNameComparer);
        }

        if (request.DuplicatePropertyPath is null)
        {
            try
            {
                JsonBodyReader.MaterializeStrings(request.ParsedBody);
            }
            catch (InvalidOperationException ex)
            {
                return new(null, ParseErrorMessage: ex.Message, HasMalformedString: true);
            }
        }
        return new(request.ParsedBody, request.DuplicatePropertyPath);
    }
}
