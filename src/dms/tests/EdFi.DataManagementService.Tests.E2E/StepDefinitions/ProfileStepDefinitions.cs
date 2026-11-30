// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using EdFi.DataManagementService.Tests.E2E.Authorization;
using EdFi.DataManagementService.Tests.E2E.Extensions;
using EdFi.DataManagementService.Tests.E2E.Management;
using EdFi.DataManagementService.Tests.E2E.Profiles;
using FluentAssertions;
using Microsoft.Playwright;
using Reqnroll;

namespace EdFi.DataManagementService.Tests.E2E.StepDefinitions;

/// <summary>
/// Step definitions for profile-related E2E tests.
/// Handles profile authorization setup, profile header requests, and filtered response validation.
/// </summary>
[Binding]
public class ProfileStepDefinitions(
    PlaywrightContext playwrightContext,
    TestLogger logger,
    ScenarioContext scenarioContext
)
{
    // Keep singularization lightweight and deterministic for URL endpoint names.
    private static string SingularizeResourceName(string pluralName)
    {
        if (string.IsNullOrEmpty(pluralName))
        {
            return pluralName;
        }

        var lower = pluralName.ToLowerInvariant();

        if (lower.EndsWith("ies", StringComparison.Ordinal))
        {
            return $"{pluralName[..^3]}y";
        }

        if (
            lower.EndsWith("ches", StringComparison.Ordinal)
            || lower.EndsWith("shes", StringComparison.Ordinal)
            || lower.EndsWith("xes", StringComparison.Ordinal)
            || lower.EndsWith("zes", StringComparison.Ordinal)
            || lower.EndsWith("ses", StringComparison.Ordinal)
        )
        {
            return pluralName[..^2];
        }

        if (lower.EndsWith("s", StringComparison.Ordinal) && !lower.EndsWith("ss", StringComparison.Ordinal))
        {
            return pluralName[..^1];
        }

        return pluralName;
    }

    private readonly PlaywrightContext _playwrightContext = playwrightContext;
    private readonly TestLogger _logger = logger;
    private readonly ScenarioContext _scenarioContext = scenarioContext;

    private IAPIResponse _apiResponse = null!;
    private string _id = string.Empty;
    private string _location = string.Empty;
    private string _dmsToken = string.Empty;
    private readonly ScenarioVariables _scenarioVariables = new();
    private const string ApiResponseContextKey = "apiResponse";
    private const string IdContextKey = "id";
    private static readonly Lazy<Dictionary<string, HashSet<string>>> _profileCoverageByName = new(
        BuildProfileCoverageByName
    );

    #region Given - Profile Creation and Setup

    /// <summary>
    /// Creates a profile dynamically during the test scenario.
    /// This allows testing of profiles with validation errors that would not be loaded at startup.
    /// </summary>
    [Given(@"a profile ""([^""]*)"" is created with XML")]
    public async Task GivenAProfileIsCreatedWithXml(string profileName, string profileXml)
    {
        try
        {
            _logger.log.Information("Creating test profile: {ProfileName}", profileName);

            int profileId = await ProfileAwareAuthorizationProvider.CreateProfile(
                profileName,
                profileXml,
                await SystemAdministrator.GetToken()
            );

            ProfileTestData.RegisterProfile(profileName, profileId);

            _logger.log.Information(
                "Profile '{ProfileName}' created with ID: {ProfileId}",
                profileName,
                profileId
            );
        }
        catch (Exception ex)
        {
            _logger.log.Error(ex, "Failed to create profile '{ProfileName}'", profileName);
            throw;
        }
    }

    /// <summary>
    /// Creates a profile using XML loaded from a file in the test project.
    /// </summary>
    [Given(@"a profile ""([^""]*)"" is created from XML file ""([^""]*)""")]
    public async Task GivenAProfileIsCreatedFromXmlFile(string profileName, string relativePath)
    {
        string profileXml = ProfileXmlFileLoader.LoadProfileXml(relativePath, profileName);
        await GivenAProfileIsCreatedWithXml(profileName, profileXml);
    }

    #endregion

    #region Given - Authorization with Profiles

    /// <summary>
    /// Sets up authorization with a single profile assigned to the application.
    /// </summary>
    [Given(
        @"the claimSet ""([^""]*)"" is authorized with profile ""([^""]*)"" and namespacePrefixes ""([^""]*)"""
    )]
    public async Task GivenTheClaimSetIsAuthorizedWithProfileAndNamespaces(
        string claimSetName,
        string profileName,
        string namespacePrefixes
    )
    {
        await SetAuthorizationTokenWithProfiles(namespacePrefixes, string.Empty, claimSetName, profileName);
    }

    /// <summary>
    /// Sets up authorization with multiple profiles assigned to the application.
    /// Profile names should be comma-separated.
    /// </summary>
    [Given(
        @"the claimSet ""([^""]*)"" is authorized with profiles ""([^""]*)"" and namespacePrefixes ""([^""]*)"""
    )]
    public async Task GivenTheClaimSetIsAuthorizedWithProfilesAndNamespaces(
        string claimSetName,
        string profileNames,
        string namespacePrefixes
    )
    {
        await SetAuthorizationTokenWithProfiles(
            namespacePrefixes,
            string.Empty,
            claimSetName,
            ParseCommaSeparatedProfiles(profileNames)
        );
    }

    /// <summary>
    /// Sets up authorization with multiple profiles assigned to the application.
    /// Profile names should be comma-separated.
    /// </summary>
    [Given(
        @"the claimSet ""([^""]*)"" is authorized with profiles ""([^""]*)"" and namespacePrefixes ""([^""]*)"" and educationOrganizationIds ""([^""]*)"""
    )]
    public async Task GivenTheClaimSetIsAuthorizedWithProfilesAndNamespacesAndEducationOrganizationIds(
        string claimSetName,
        string profileNames,
        string namespacePrefixes,
        string educationOrganizationIds
    )
    {
        await SetAuthorizationTokenWithProfiles(
            namespacePrefixes,
            educationOrganizationIds,
            claimSetName,
            ParseCommaSeparatedProfiles(profileNames)
        );
    }

    /// <summary>
    /// Sets up authorization without any profiles (for comparison testing).
    /// </summary>
    [Given(@"the claimSet ""([^""]*)"" is authorized without profiles and namespacePrefixes ""([^""]*)""")]
    public async Task GivenTheClaimSetIsAuthorizedWithoutProfilesAndNamespaces(
        string claimSetName,
        string namespacePrefixes
    )
    {
        await SetAuthorizationTokenWithProfiles(namespacePrefixes, string.Empty, claimSetName);
    }

    private async Task SetAuthorizationTokenWithProfiles(
        string namespacePrefixes,
        string educationOrganizationIds,
        string claimSetName,
        params string[] profileNames
    )
    {
        await ProfileAwareAuthorizationProvider.CreateClientCredentialsWithProfiles(
            Guid.NewGuid().ToString(),
            "Profile Test User",
            "profiletest@example.com",
            namespacePrefixes,
            educationOrganizationIds,
            await SystemAdministrator.GetToken(),
            claimSetName,
            profileNames
        );

        string bearerToken = await ProfileAwareAuthorizationProvider.GetToken();
        _dmsToken = $"Bearer {bearerToken}";
        _scenarioContext["dmsToken"] = _dmsToken;

        // Store assigned profiles for use in POST requests (multi-profile apps require Content-Type)
        _scenarioContext["assignedProfiles"] = profileNames;
    }

    #endregion

    #region Given - Data Setup

    /// <summary>
    /// Creates descriptors needed for the test data.
    /// Uses a non-profile token for descriptor creation to avoid profile-based resource restrictions.
    /// The profile test user's token may be restricted from creating descriptors not in the profile.
    /// </summary>
    [Given(@"the system has these descriptors")]
    [Scope(Feature = "Profile Response Filtering")]
    [Scope(Feature = "Profile Resolution")]
    [Scope(Feature = "Profile Header Validation")]
    [Scope(Feature = "Multi-Resource Profile Usage")]
    [Scope(Feature = "Profile Collection Item Filtering")]
    [Scope(Feature = "Profile Extension Filtering")]
    [Scope(Feature = "Profile Write Filtering")]
    [Scope(Feature = "Profile Creatability Validation")]
    [Scope(Feature = "Profile PUT Merge Functionality")]
    [Scope(Feature = "Profile Nested Identity Preservation")]
    [Scope(Feature = "Profile Undefined and Misconfigured Usage")]
    [Scope(Feature = "Profile Response Content Types")]
    [Scope(Feature = "Profile Embedded Object Filtering")]
    [Scope(Feature = "Profile Assigned Profiles")]
    [Scope(Feature = "Profile Definition Advanced Filtering")]
    [Scope(Feature = "Profile Reference Filtering")]
    [Scope(Feature = "Profile XML File Definition Validation")]
    [Scope(Feature = "Profile XML File Method Usage")]
    public async Task GivenTheSystemHasTheseDescriptors(DataTable dataTable)
    {
        string descriptorToken = await GetTokenForExtensionDescriptors();
        var descriptorHeaders = new List<KeyValuePair<string, string>>
        {
            new("Authorization", $"Bearer {descriptorToken}"),
        };

        foreach (DataTableRow row in dataTable.Rows)
        {
            string descriptorValue = row["descriptorValue"];
            (string descriptorName, Dictionary<string, object> descriptorBody) = ExtractDescriptorBody(
                descriptorValue
            );

            string url = $"data/ed-fi/{descriptorName}";
            _logger.log.Information($"Creating descriptor: {descriptorName} at {url}");

            IAPIResponse response = await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataObject = descriptorBody, Headers = descriptorHeaders }
            )!;

            string body = await response.TextAsync();
            _logger.log.Information($"Descriptor response: {response.Status} - {body}");

            response
                .Status.Should()
                .BeOneOf([200, 201], $"POST for descriptor {descriptorName} failed:\n{body}");
        }
    }

    /// <summary>
    /// Creates entities needed for the test data (e.g., schools, schoolYearTypes).
    /// Uses a non-profile token with E2E-NoFurtherAuthRequiredClaimSet to have broad permissions.
    /// </summary>
    [Given(@"the system has these ""([^""]*)""")]
    [Scope(Feature = "Profile Nested Identity Preservation")]
    public async Task GivenTheSystemHasTheseEntities(string entityType, DataTable dataTable)
    {
        string token = await GetTokenForPrerequisiteEntities();
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", $"Bearer {token}"),
            new("Content-Type", "application/json"),
        };

        // First create any descriptors referenced in the data
        foreach (var descriptor in dataTable.ExtractDescriptors())
        {
            string descriptorName = descriptor["descriptorName"]?.ToString() ?? "";
            string url = $"data/ed-fi/{descriptorName}";
            _logger.log.Information($"Creating prerequisite descriptor: {descriptorName}");

            IAPIResponse response = await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataObject = descriptor, Headers = headers }
            )!;

            string body = await response.TextAsync();
            _logger.log.Information($"Descriptor response: {response.Status} - {body}");

            response
                .Status.Should()
                .BeOneOf([200, 201], $"POST for {entityType} descriptor {descriptorName} failed:\n{body}");
        }

        // Then create the entities
        foreach (var row in dataTable.Rows)
        {
            string url = $"data/ed-fi/{entityType}";
            string body = row.Parse();
            _logger.log.Information($"Creating {entityType} at {url}");

            IAPIResponse response = await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!;

            string responseBody = await response.TextAsync();
            _logger.log.Information($"Response: {response.Status} - {responseBody}");

            response.Status.Should().BeOneOf([200, 201], $"POST for {entityType} failed:\n{responseBody}");
        }
    }

    /// <summary>
    /// Gets a token with EdFiSandbox claimset for creating extension descriptors.
    /// The E2E-NoFurtherAuthRequiredClaimSet doesn't include permissions for extension-only
    /// descriptors like CTEProgramServiceDescriptor, so we use EdFiSandbox which does.
    /// </summary>
    private static async Task<string> GetTokenForExtensionDescriptors()
    {
        await ProfileAwareAuthorizationProvider.CreateClientCredentialsWithProfiles(
            $"Descriptor Creator {Guid.NewGuid()}",
            "Descriptor Creator",
            "descriptor@test.com",
            "uri://ed-fi.org, uri://sample.ed-fi.org",
            "",
            await SystemAdministrator.GetToken(),
            "EdFiSandbox"
        );

        return await ProfileAwareAuthorizationProvider.GetToken();
    }

    /// <summary>
    /// Gets a token with E2E-NoFurtherAuthRequiredClaimSet for creating prerequisite entities.
    /// This claimset has broad permissions including SchoolYearType which EdFiSandbox lacks.
    /// </summary>
    private static async Task<string> GetTokenForPrerequisiteEntities()
    {
        await ProfileAwareAuthorizationProvider.CreateClientCredentialsWithProfiles(
            $"Entity Creator {Guid.NewGuid()}",
            "Entity Creator",
            "entity@test.com",
            "uri://ed-fi.org",
            "",
            await SystemAdministrator.GetToken(),
            "E2E-NoFurtherAuthRequiredClaimSet"
        );

        return await ProfileAwareAuthorizationProvider.GetToken();
    }

    /// <summary>
    /// Gets a token without profile assignments for resilient setup-data POSTs.
    /// Includes common namespace prefixes used across profile-focused E2E features.
    /// </summary>
    private static async Task<string> GetTokenForSeedData()
    {
        await ProfileAwareAuthorizationProvider.CreateClientCredentialsWithProfiles(
            $"Seed Data Creator {Guid.NewGuid()}",
            "Seed Data Creator",
            "seeddata@test.com",
            "uri://ed-fi.org, uri://sample.ed-fi.org, uri://tpdm.ed-fi.org, uri://homograph.ed-fi.org",
            "",
            await SystemAdministrator.GetToken(),
            "E2E-NoFurtherAuthRequiredClaimSet"
        );

        return await ProfileAwareAuthorizationProvider.GetToken();
    }

    private static (string, Dictionary<string, object>) ExtractDescriptorBody(string descriptorValue)
    {
        // Extract the descriptor type name from the URI (e.g., "CTEProgramServiceDescriptor")
        string descriptorTypeName = descriptorValue.Split('#')[0][(descriptorValue.LastIndexOf('/') + 1)..];

        // Convert to camelCase for API endpoint (e.g., "cteProgramServiceDescriptors")
        // Handles acronyms like 'CTE' by lowercasing all leading uppercase chars
        string descriptorName = ToCamelCase(descriptorTypeName) + 's';

        // eg: "Tenth Grade"
        string codeValue = descriptorValue.Split('#')[1];
        // eg: "uri://ed-fi.org/GradeLevelDescriptor"
        string namespaceName = descriptorValue.Split('#')[0];

        return (
            descriptorName,
            new Dictionary<string, object>()
            {
                { "codeValue", codeValue },
                { "description", codeValue },
                { "namespace", namespaceName },
                { "shortDescription", codeValue },
            }
        );
    }

    /// <summary>
    /// Converts a PascalCase string to camelCase, handling acronyms properly.
    /// E.g., "CTEProgramService" becomes "cteProgramService"
    /// </summary>
    private static string ToCamelCase(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        // Find the index where lowercase starts
        int lowercaseStart = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsLower(value[i]))
            {
                lowercaseStart = i;
                break;
            }
        }

        // If all uppercase or single char, lowercase everything
        if (lowercaseStart == 0)
        {
            lowercaseStart = 1;
        }

        // For acronyms like "CTE" followed by "Program", we want "cteProgram"
        // So lowercase all chars up to (but not including) the last uppercase before the lowercase
        if (lowercaseStart > 1)
        {
            lowercaseStart--;
        }

        return value[..lowercaseStart].ToLowerInvariant() + value[lowercaseStart..];
    }

    /// <summary>
    /// Creates a resource using POST and stores the ID for later use.
    /// Uses profile-aware authorization token.
    /// </summary>
    [Given(@"a profile test POST request is made to ""([^""]*)"" with")]
    public async Task GivenAProfileTestPOSTRequestIsMadeToWith(string url, string body)
    {
        url = AddDataPrefixIfNecessary(url);
        await ExecutePostRequest(url, body);

        _apiResponse
            .Status.Should()
            .BeOneOf([200, 201], $"Given post to {url} failed:\n{await _apiResponse.TextAsync()}");
    }

    #endregion

    #region When - Requests with Profile Headers

    /// <summary>
    /// Makes a GET request with an explicit profile Accept header.
    /// Format: application/vnd.ed-fi.{resource}.{profile}.readable+json
    /// </summary>
    [When(@"a GET request is made to ""([^""]*)"" with profile ""([^""]*)"" for resource ""([^""]*)""")]
    public async Task WhenAGETRequestIsMadeToWithProfile(string url, string profileName, string resourceName)
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        // Both resource name and profile name are lowercased per Ed-Fi convention
        string acceptHeader =
            $"application/vnd.ed-fi.{resourceName.ToLowerInvariant()}.{profileName.ToLowerInvariant()}.readable+json";

        _logger.log.Information($"GET url: {url}");
        _logger.log.Information($"Accept header: {acceptHeader}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Accept", acceptHeader),
        };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.GetAsync(url, new() { Headers = headers })!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    /// <summary>
    /// Makes a GET request without an Accept header (for implicit profile testing).
    /// </summary>
    [When(@"a GET request is made to ""([^""]*)"" without profile header")]
    public async Task WhenAGETRequestIsMadeToWithoutProfileHeader(string url)
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        _logger.log.Information($"GET url (no profile header): {url}");

        var headers = new List<KeyValuePair<string, string>> { new("Authorization", _dmsToken) };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.GetAsync(url, new() { Headers = headers })!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    /// <summary>
    /// Makes a GET request with a custom Accept header value (for error testing).
    /// </summary>
    [When(@"a GET request is made to ""([^""]*)"" with Accept header ""([^""]*)""")]
    public async Task WhenAGETRequestIsMadeToWithAcceptHeader(string url, string acceptHeader)
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        _logger.log.Information($"GET url: {url}");
        _logger.log.Information($"Accept header: {acceptHeader}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Accept", acceptHeader),
        };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.GetAsync(url, new() { Headers = headers })!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    /// <summary>
    /// Makes a POST request with an explicit profile Content-Type header for write filtering tests.
    /// Format: application/vnd.ed-fi.{resource}.{profile}.writable+json
    /// </summary>
    [When(
        @"a POST request is made to ""([^""]*)"" with profile ""([^""]*)"" for resource ""([^""]*)"" with body"
    )]
    public async Task WhenAPOSTRequestIsMadeToWithProfileForResourceWithBody(
        string url,
        string profileName,
        string resourceName,
        string body
    )
    {
        url = AddDataPrefixIfNecessary(url);

        _logger.log.Information($"POST url: {url}");
        _logger.log.Information($"POST body: {body}");

        List<KeyValuePair<string, string>> headers = GetWritableProfileHeaders(profileName, resourceName);

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");

        ExtractIdFromResponse();
    }

    [When(@"a POST request is made to ""([^""]*)"" without profile header with body")]
    public async Task WhenAPOSTRequestIsMadeToWithoutProfileHeaderWithBody(string url, string body)
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        _logger.log.Information($"POST url (no profile header): {url}");
        _logger.log.Information($"POST body: {body}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Content-Type", "application/json"),
        };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");

        ExtractIdFromResponse();
    }

    [When(@"a POST request is made to ""([^""]*)"" with Content-Type header ""([^""]*)"" and body")]
    public async Task WhenAPOSTRequestIsMadeToWithContentTypeHeaderAndBody(
        string url,
        string contentType,
        string body
    )
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        _logger.log.Information($"POST url: {url}");
        _logger.log.Information($"Content-Type header: {contentType}");
        _logger.log.Information($"POST body: {body}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Content-Type", contentType),
        };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");

        ExtractIdFromResponse();
    }

    /// <summary>
    /// Makes a PUT request with an explicit profile Content-Type header for write filtering tests.
    /// Format: application/vnd.ed-fi.{resource}.{profile}.writable+json
    /// </summary>
    [When(
        @"a PUT request is made to ""([^""]*)"" with profile ""([^""]*)"" for resource ""([^""]*)"" with body"
    )]
    public async Task WhenAPUTRequestIsMadeToWithProfileForResourceWithBody(
        string url,
        string profileName,
        string resourceName,
        string body
    )
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        // Replace {id} placeholder in body with actual id
        body = body.Replace("{id}", id);

        _logger.log.Information($"PUT url: {url}");
        _logger.log.Information($"PUT body: {body}");

        List<KeyValuePair<string, string>> headers = GetWritableProfileHeaders(profileName, resourceName);

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PutAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    [When(
        @"a PUT request is made to ""([^""]*)"" with profile ""([^""]*)"" for resource ""([^""]*)"" and if-match variable ""([^""]*)"" with body"
    )]
    public async Task WhenAPUTRequestIsMadeToWithProfileForResourceAndIfMatchVariableWithBody(
        string url,
        string profileName,
        string resourceName,
        string ifMatchVariableName,
        string body
    )
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        body = body.Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        string ifMatch = _scenarioVariables.GetValueByName(ifMatchVariableName);

        _logger.log.Information($"PUT url: {url}");
        _logger.log.Information($"PUT body: {body}");
        _logger.log.Information($"If-Match variable: {ifMatchVariableName}");

        List<KeyValuePair<string, string>> headers = GetWritableProfileHeaders(
            profileName,
            resourceName,
            ifMatch
        );

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PutAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    /// <summary>
    /// Makes a DELETE request. DELETE never carries a profile header.
    /// </summary>
    [When(@"a DELETE request is made to ""([^""]*)"" without profile header")]
    public async Task WhenADELETERequestIsMadeToWithoutProfileHeader(string url)
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        _logger.log.Information($"DELETE url: {url}");

        var headers = new List<KeyValuePair<string, string>> { new("Authorization", _dmsToken) };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.DeleteAsync(url, new() { Headers = headers })!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    [When(@"a PUT request is made to ""([^""]*)"" without profile header with body")]
    public async Task WhenAPUTRequestIsMadeToWithoutProfileHeaderWithBody(string url, string body)
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        body = body.Replace("{id}", id);

        _logger.log.Information($"PUT url (no profile header): {url}");
        _logger.log.Information($"PUT body: {body}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Content-Type", "application/json"),
        };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PutAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    [When(@"a PUT request is made to ""([^""]*)"" with Content-Type header ""([^""]*)"" and body")]
    public async Task WhenAPUTRequestIsMadeToWithContentTypeHeaderAndBody(
        string url,
        string contentType,
        string body
    )
    {
        string id = GetCurrentId();

        url = AddDataPrefixIfNecessary(url)
            .Replace("{id}", id)
            .ReplacePlaceholdersWithDictionaryValues(_scenarioVariables.VariableByName);

        body = body.Replace("{id}", id);

        _logger.log.Information($"PUT url: {url}");
        _logger.log.Information($"Content-Type header: {contentType}");
        _logger.log.Information($"PUT body: {body}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Content-Type", contentType),
        };

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PutAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {await _apiResponse.TextAsync()}");
    }

    #endregion

    #region Then - Response Validation

    /// <summary>
    /// Verifies the response status code.
    /// </summary>
    [Then(@"the profile response status is (\d+)")]
    public void ThenTheProfileResponseStatusIs(int expectedStatus)
    {
        IAPIResponse apiResponse = GetCurrentApiResponse();
        string body = apiResponse.TextAsync().Result;
        _logger.log.Information($"Validating status {expectedStatus}, actual: {apiResponse.Status}");
        apiResponse.Status.Should().Be(expectedStatus, body);
    }

    [Then(@"the profile response status is (\d+) or (\d+)")]
    public void ThenTheProfileResponseStatusIsOneOf(int firstStatus, int secondStatus)
    {
        IAPIResponse apiResponse = GetCurrentApiResponse();
        string body = apiResponse.TextAsync().Result;
        _logger.log.Information(
            $"Validating status {firstStatus} or {secondStatus}, actual: {apiResponse.Status}"
        );
        apiResponse
            .Status.Should()
            .BeOneOf(
                new[] { firstStatus, secondStatus },
                $"Expected status {firstStatus} or {secondStatus}. Response: {body}"
            );
    }

    /// <summary>
    /// Verifies that the response body contains only the specified fields (plus identity fields).
    /// Fields should be comma-separated.
    /// </summary>
    [Then(@"the response body should only contain fields ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldOnlyContainFields(string expectedFieldsCsv)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        HashSet<string> expectedFields = expectedFieldsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Identity fields and metadata are always included
        expectedFields.Add("id");
        expectedFields.Add("_lastModifiedDate");
        expectedFields.Add("_etag");

        foreach (JsonObject obj in objects)
        {
            IEnumerable<string> actualFields = obj.Select(kvp => kvp.Key);

            foreach (string actualField in actualFields)
            {
                expectedFields
                    .Should()
                    .Contain(
                        actualField,
                        $"Field '{actualField}' was present but not expected. Response: {obj}"
                    );
            }
        }
    }

    /// <summary>
    /// Verifies the response body is an empty JSON array, such as a query that matched nothing.
    /// </summary>
    [Then(@"the response body should be an empty array")]
    public async Task ThenTheResponseBodyShouldBeAnEmptyArray()
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();

        JsonNode
            .Parse(responseBody)
            .Should()
            .BeOfType<JsonArray>()
            .Which.Should()
            .BeEmpty($"Response: {responseBody}");
    }

    /// <summary>
    /// Verifies that the response body does not contain the specified fields.
    /// Fields should be comma-separated.
    /// </summary>
    [Then(@"the response body should not contain fields ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldNotContainFields(string excludedFieldsCsv)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        HashSet<string> excludedFields = excludedFieldsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (JsonObject obj in objects)
        {
            foreach (string excludedField in excludedFields)
            {
                obj.ContainsKey(excludedField)
                    .Should()
                    .BeFalse($"Field '{excludedField}' should not be present. Response: {obj}");
            }
        }
    }

    /// <summary>
    /// Verifies that the response body contains the specified fields.
    /// Fields should be comma-separated.
    /// </summary>
    [Then(@"the response body should contain fields ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldContainFields(string requiredFieldsCsv)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        HashSet<string> requiredFields = requiredFieldsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (JsonObject obj in objects)
        {
            foreach (string requiredField in requiredFields)
            {
                obj.ContainsKey(requiredField)
                    .Should()
                    .BeTrue($"Field '{requiredField}' should be present. Response: {obj}");
            }
        }
    }

    /// <summary>
    /// Verifies that a collection field contains only items matching the filter criteria.
    /// </summary>
    [Then(@"the ""([^""]*)"" collection should only contain items where ""([^""]*)"" is ""([^""]*)""")]
    public async Task ThenTheCollectionShouldOnlyContainItemsWhere(
        string collectionName,
        string propertyName,
        string expectedValue
    )
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] rootObjects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        foreach (JsonObject rootObject in rootObjects)
        {
            if (rootObject.TryGetPropertyValue(collectionName, out JsonNode? collectionNode))
            {
                JsonArray collection = collectionNode!.AsArray();

                foreach (JsonNode? item in collection)
                {
                    if (
                        item is JsonObject itemObj
                        && itemObj.TryGetPropertyValue(propertyName, out JsonNode? propValue)
                    )
                    {
                        string? actualValue = propValue?.ToString();
                        actualValue
                            .Should()
                            .Be(
                                expectedValue,
                                $"Collection item property '{propertyName}' should be '{expectedValue}' but was '{actualValue}'"
                            );
                    }
                }
            }
        }
    }

    /// <summary>
    /// Verifies that a collection field does not contain items matching the filter criteria.
    /// </summary>
    [Then(@"the ""([^""]*)"" collection should not contain items where ""([^""]*)"" is ""([^""]*)""")]
    public async Task ThenTheCollectionShouldNotContainItemsWhere(
        string collectionName,
        string propertyName,
        string excludedValue
    )
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] rootObjects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        foreach (JsonObject rootObject in rootObjects)
        {
            if (rootObject.TryGetPropertyValue(collectionName, out JsonNode? collectionNode))
            {
                JsonArray collection = collectionNode!.AsArray();

                foreach (JsonNode? item in collection)
                {
                    if (
                        item is JsonObject itemObj
                        && itemObj.TryGetPropertyValue(propertyName, out JsonNode? propValue)
                    )
                    {
                        string? actualValue = propValue?.ToString();
                        actualValue
                            .Should()
                            .NotBe(
                                excludedValue,
                                $"Collection should not contain items where '{propertyName}' is '{excludedValue}'"
                            );
                    }
                }
            }
        }
    }

    /// <summary>
    /// Verifies that the response body contains a value at the specified JSON path.
    /// Path uses dot notation (e.g., "_ext.sample.isExemplary").
    /// </summary>
    [Then(@"the response body should contain path ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldContainPath(string jsonPath)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        string[] pathParts = jsonPath.Split('.');

        foreach (JsonObject obj in objects)
        {
            bool pathExists = TryResolvePath(obj, pathParts, out _, out string failedAtPart);
            pathExists
                .Should()
                .BeTrue(
                    $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {obj}"
                );
        }
    }

    /// <summary>
    /// Verifies that the response body does not contain the specified JSON path.
    /// Path uses dot notation (e.g., "_ext.sample.cteProgramService").
    /// </summary>
    [Then(@"the response body should not contain path ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldNotContainPath(string jsonPath)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        // Handle both single object and array responses
        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        string[] pathParts = jsonPath.Split('.');

        foreach (JsonObject obj in objects)
        {
            bool pathExists = TryResolvePath(obj, pathParts, out _, out _);

            pathExists
                .Should()
                .BeFalse($"Path '{jsonPath}' should not exist in response but was found. Response: {obj}");
        }
    }

    /// <summary>
    /// Verifies that the response body contains a specific value at the specified JSON path.
    /// Path uses dot notation (e.g., "_ext.sample.isExemplary").
    /// </summary>
    [Then(@"the response body path ""([^""]*)"" should have value ""([^""]*)""")]
    public async Task ThenTheResponseBodyPathShouldHaveValue(string jsonPath, string expectedValue)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;
        string[] pathParts = jsonPath.Split('.');

        if (
            responseJson is JsonArray
            && pathParts is [string firstPathPart, ..]
            && int.TryParse(firstPathPart, out _)
        )
        {
            bool pathExists = TryResolvePath(
                responseJson,
                pathParts,
                out JsonNode? current,
                out string failedAtPart
            );
            pathExists
                .Should()
                .BeTrue(
                    $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {responseBody}"
                );

            AssertJsonPathValue(jsonPath, expectedValue, current);
            return;
        }

        // Handle both single object and array responses
        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        foreach (JsonObject obj in objects)
        {
            bool pathExists = TryResolvePath(obj, pathParts, out JsonNode? current, out string failedAtPart);
            pathExists
                .Should()
                .BeTrue(
                    $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {obj}"
                );

            AssertJsonPathValue(jsonPath, expectedValue, current);
        }
    }

    private static void AssertJsonPathValue(string jsonPath, string expectedValue, JsonNode? current)
    {
        string? actualValue = current?.ToString();
        actualValue
            .Should()
            .Be(
                expectedValue,
                $"Path '{jsonPath}' should have value '{expectedValue}' but was '{actualValue}'"
            );
    }

    [When(@"the response body path ""([^""]*)"" is stored as variable ""([^""]*)""")]
    [Then(@"the response body path ""([^""]*)"" is stored as variable ""([^""]*)""")]
    public async Task WhenTheResponseBodyPathIsStoredAsVariable(string jsonPath, string variableName)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        string[] pathParts = jsonPath.Split('.');
        bool pathExists = TryResolvePath(
            responseJson,
            pathParts,
            out JsonNode? current,
            out string failedAtPart
        );

        pathExists
            .Should()
            .BeTrue(
                $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {responseBody}"
            );

        current
            .Should()
            .NotBeNull($"Path '{jsonPath}' should resolve to a non-null value. Response: {responseBody}");

        _scenarioVariables.Add(variableName, current!.ToString());
    }

    [Then(@"the response body path ""([^""]*)"" should equal variable ""([^""]*)""")]
    public async Task ThenTheResponseBodyPathShouldEqualVariable(string jsonPath, string variableName)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        string[] pathParts = jsonPath.Split('.');
        bool pathExists = TryResolvePath(
            responseJson,
            pathParts,
            out JsonNode? current,
            out string failedAtPart
        );

        pathExists
            .Should()
            .BeTrue(
                $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {responseBody}"
            );

        current
            .Should()
            .NotBeNull($"Path '{jsonPath}' should resolve to a non-null value. Response: {responseBody}");

        current!
            .ToString()
            .Should()
            .Be(
                _scenarioVariables.GetValueByName(variableName),
                $"Path '{jsonPath}' should match the stored value in variable '{variableName}'."
            );
    }

    [Then(@"the response body path ""([^""]*)"" should not equal variable ""([^""]*)""")]
    public async Task ThenTheResponseBodyPathShouldNotEqualVariable(string jsonPath, string variableName)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        JsonObject[] objects = responseJson is JsonArray jsonArray
            ? jsonArray.Select(item => item!.AsObject()).ToArray()
            : [responseJson.AsObject()];

        string[] pathParts = jsonPath.Split('.');

        foreach (JsonObject obj in objects)
        {
            bool pathExists = TryResolvePath(obj, pathParts, out JsonNode? current, out string failedAtPart);

            pathExists
                .Should()
                .BeTrue(
                    $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {responseBody}"
                );

            current
                .Should()
                .NotBeNull($"Path '{jsonPath}' should resolve to a non-null value. Response: {responseBody}");

            current!
                .ToString()
                .Should()
                .NotBe(
                    _scenarioVariables.GetValueByName(variableName),
                    $"Path '{jsonPath}' should not match the stored value in variable '{variableName}'."
                );
        }
    }

    [Then(@"the response body path ""([^""]*)"" should be a non-negative integer")]
    public async Task ThenTheResponseBodyPathShouldBeANonNegativeInteger(string jsonPath)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        string[] pathParts = jsonPath.Split('.');
        bool pathExists = TryResolvePath(
            responseJson,
            pathParts,
            out JsonNode? current,
            out string failedAtPart
        );

        pathExists
            .Should()
            .BeTrue(
                $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {responseBody}"
            );

        current
            .Should()
            .NotBeNull($"Path '{jsonPath}' should resolve to a non-null value. Response: {responseBody}");

        long.TryParse(current!.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
            .Should()
            .BeTrue($"Path '{jsonPath}' should be an integer but was '{current}'.");

        value.Should().BeGreaterThanOrEqualTo(0, $"Path '{jsonPath}' should be a non-negative integer.");
    }

    [Then(@"the response body path ""([^""]*)"" should be greater than variable ""([^""]*)""")]
    public async Task ThenTheResponseBodyPathShouldBeGreaterThanVariable(string jsonPath, string variableName)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        string[] pathParts = jsonPath.Split('.');
        bool pathExists = TryResolvePath(
            responseJson,
            pathParts,
            out JsonNode? current,
            out string failedAtPart
        );

        pathExists
            .Should()
            .BeTrue(
                $"Path '{jsonPath}' not found in response. Failed at '{failedAtPart}'. Response: {responseBody}"
            );

        current
            .Should()
            .NotBeNull($"Path '{jsonPath}' should resolve to a non-null value. Response: {responseBody}");

        long.TryParse(
                current!.ToString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long actual
            )
            .Should()
            .BeTrue($"Path '{jsonPath}' should be an integer but was '{current}'.");

        long.TryParse(
                _scenarioVariables.GetValueByName(variableName),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long stored
            )
            .Should()
            .BeTrue($"Variable '{variableName}' should hold an integer value.");

        actual
            .Should()
            .BeGreaterThan(
                stored,
                $"Path '{jsonPath}' ({actual}) should be greater than variable '{variableName}' ({stored})."
            );
    }

    [When(@"the response header ""([^""]*)"" is stored as variable ""([^""]*)""")]
    [Then(@"the response header ""([^""]*)"" is stored as variable ""([^""]*)""")]
    public void WhenTheResponseHeaderIsStoredAsVariable(string headerName, string variableName)
    {
        string headerValue = GetResponseHeaderValue(headerName);

        // The ETag response header is served as a quoted strong validator (RFC 9110 §8.8.3). Strip the
        // surrounding quotes so the stored value matches the unquoted _etag in the response body.
        if (
            headerName.Equals("etag", StringComparison.OrdinalIgnoreCase)
            && headerValue is { Length: >= 2 } and ['"', .., '"']
        )
        {
            headerValue = headerValue[1..^1];
        }

        _scenarioVariables.Add(variableName, headerValue);
    }

    [Then(@"the response header ""([^""]*)"" should equal variable ""([^""]*)""")]
    public void ThenTheResponseHeaderShouldEqualVariable(string headerName, string variableName)
    {
        string headerValue = GetResponseHeaderValue(headerName);

        headerValue
            .Should()
            .Be(
                _scenarioVariables.GetValueByName(variableName),
                $"Header '{headerName}' should match the stored value in variable '{variableName}'."
            );
    }

    [Then(@"the response header ""([^""]*)"" should not equal variable ""([^""]*)""")]
    public void ThenTheResponseHeaderShouldNotEqualVariable(string headerName, string variableName)
    {
        string headerValue = GetResponseHeaderValue(headerName);

        headerValue
            .Should()
            .NotBe(
                _scenarioVariables.GetValueByName(variableName),
                $"Header '{headerName}' should not match the stored value in variable '{variableName}'."
            );
    }

    private static bool TryResolvePath(
        JsonNode? root,
        IReadOnlyList<string> pathParts,
        out JsonNode? resolvedNode,
        out string failedAtPart
    )
    {
        JsonNode? current = root;
        failedAtPart = string.Empty;

        foreach (string part in pathParts)
        {
            if (current is JsonObject currentObj)
            {
                if (currentObj.TryGetPropertyValue(part, out JsonNode? next))
                {
                    current = next;
                    continue;
                }

                failedAtPart = part;
                resolvedNode = null;
                return false;
            }

            if (current is JsonArray currentArray && int.TryParse(part, out int index))
            {
                if (index >= 0 && index < currentArray.Count)
                {
                    current = currentArray[index];
                    continue;
                }

                failedAtPart = part;
                resolvedNode = null;
                return false;
            }

            failedAtPart = part;
            resolvedNode = null;
            return false;
        }

        resolvedNode = current;
        return true;
    }

    /// <summary>
    /// Verifies the response body contains a specific error type URN.
    /// </summary>
    [Then(@"the response body should have error type ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldHaveErrorType(string expectedType)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        if (responseJson is JsonObject jsonObject)
        {
            if (jsonObject.TryGetPropertyValue("type", out JsonNode? typeNode))
            {
                string? actualType = typeNode?.ToString();
                actualType.Should().Contain(expectedType, $"Response: {responseBody}");
            }
            else
            {
                throw new AssertionException($"Response does not contain 'type' field: {responseBody}");
            }
        }
    }

    /// <summary>
    /// Verifies the response body errors array contains a specific message.
    /// </summary>
    [Then(@"the response body should have error message ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldHaveErrorMessage(string expectedMessage)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        if (responseJson is JsonObject jsonObject)
        {
            if (
                jsonObject.TryGetPropertyValue("errors", out JsonNode? errorsNode)
                && errorsNode is JsonArray errorsArray
            )
            {
                List<string?> errorMessages = errorsArray.Select(e => e?.ToString()).ToList();
                errorMessages
                    .Should()
                    .Contain(
                        e => e != null && e.Contains(expectedMessage),
                        $"Expected errors to contain '{expectedMessage}'. Actual errors: {string.Join(", ", errorMessages)}. Response: {responseBody}"
                    );
            }
            else
            {
                throw new AssertionException($"Response does not contain 'errors' array: {responseBody}");
            }
        }
    }

    /// <summary>
    /// Verifies the response body contains a specific problem details detail value.
    /// </summary>
    [Then(@"the response body should have detail ""([^""]*)""")]
    public async Task ThenTheResponseBodyShouldHaveDetail(string expectedDetail)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode? responseJson = JsonNode.Parse(responseBody);
        responseJson.Should().NotBeNull("Response should be valid JSON");

        if (responseJson is JsonObject jsonObject)
        {
            if (jsonObject.TryGetPropertyValue("detail", out JsonNode? detailNode))
            {
                string? actualDetail = detailNode?.ToString();
                actualDetail.Should().Be(expectedDetail, $"Response: {responseBody}");
            }
            else
            {
                throw new AssertionException($"Response does not contain 'detail' field: {responseBody}");
            }
        }
        else
        {
            throw new AssertionException(
                $"Response should be a JSON object but was {responseJson?.GetType().Name ?? "null"}: {responseBody}"
            );
        }
    }

    /// <summary>
    /// Verifies at least one entry in the response errors array matches the regex pattern.
    /// </summary>
    [Then(@"the response body errors should match regex ""([^""]*)""")]
    public async Task ThenTheResponseBodyErrorsShouldMatchRegex(string regexPattern)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode? responseJson = JsonNode.Parse(responseBody);
        responseJson.Should().NotBeNull("Response should be valid JSON");

        if (responseJson is JsonObject jsonObject)
        {
            if (
                jsonObject.TryGetPropertyValue("errors", out JsonNode? errorsNode)
                && errorsNode is JsonArray errorsArray
            )
            {
                List<string> errorMessages = errorsArray
                    .Select(e => e?.ToString())
                    .Where(message => !string.IsNullOrEmpty(message))
                    .Select(message => message!)
                    .ToList();

                errorMessages
                    .Exists(message => Regex.IsMatch(message, regexPattern))
                    .Should()
                    .BeTrue(
                        $"Expected at least one error to match regex '{regexPattern}'. Actual errors: {string.Join(", ", errorMessages)}. Response: {responseBody}"
                    );
            }
            else
            {
                throw new AssertionException($"Response does not contain 'errors' array: {responseBody}");
            }
        }
        else
        {
            throw new AssertionException(
                $"Response should be a JSON object but was {responseJson?.GetType().Name ?? "null"}: {responseBody}"
            );
        }
    }

    /// <summary>
    /// Verifies problem details status field equals the HTTP response status code.
    /// </summary>
    [Then(@"the response body status should equal the response status code")]
    public async Task ThenTheResponseBodyStatusShouldEqualTheResponseStatusCode()
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? responseJson = JsonNode.Parse(responseBody);
        responseJson.Should().NotBeNull("Response should be valid JSON");

        if (responseJson is JsonObject jsonObject)
        {
            if (jsonObject.TryGetPropertyValue("status", out JsonNode? statusNode))
            {
                int? bodyStatus = statusNode?.GetValue<int>();
                bodyStatus.Should().Be(GetCurrentApiResponse().Status, $"Response: {responseBody}");
            }
            else
            {
                throw new AssertionException($"Response does not contain 'status' field: {responseBody}");
            }
        }
        else
        {
            throw new AssertionException(
                $"Response should be a JSON object but was {responseJson?.GetType().Name ?? "null"}: {responseBody}"
            );
        }
    }

    /// <summary>
    /// Verifies response headers for the last profile request.
    /// Expected headers are provided as a JSON object.
    /// </summary>
    [Then(@"the profile response headers include")]
    public void ThenTheProfileResponseHeadersInclude(string headers)
    {
        JsonNode expectedHeaders = JsonNode.Parse(headers)!;
        IAPIResponse apiResponse = GetCurrentApiResponse();

        foreach ((string? key, JsonNode? value) in expectedHeaders.AsObject())
        {
            string expectedValue = value?.ToString() ?? string.Empty;

            string? actualHeaderKey = apiResponse.Headers.Keys.FirstOrDefault(k =>
                k.Equals(key, StringComparison.OrdinalIgnoreCase)
            );

            actualHeaderKey.Should().NotBeNull($"Response should include header '{key}'");

            apiResponse
                .Headers[actualHeaderKey!]
                .Should()
                .Contain(expectedValue, $"Header '{key}' should contain '{expectedValue}'");
        }
    }

    /// <summary>
    /// Verifies that a collection item at a specific index has a property with the expected value.
    /// </summary>
    [Then(@"the ""([^""]*)"" collection item at index (\d+) should have ""([^""]*)"" value ""([^""]*)""")]
    public async Task ThenTheCollectionItemAtIndexShouldHaveValue(
        string collectionName,
        int index,
        string propertyName,
        string expectedValue
    )
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        JsonObject rootObject = responseJson is JsonArray jsonArray
            ? jsonArray[0]!.AsObject()
            : responseJson.AsObject();

        if (rootObject.TryGetPropertyValue(collectionName, out JsonNode? collectionNode))
        {
            JsonArray collection = collectionNode!.AsArray();

            collection
                .Count.Should()
                .BeGreaterThan(index, $"Collection '{collectionName}' does not have item at index {index}");

            JsonObject item = collection[index]!.AsObject();

            if (item.TryGetPropertyValue(propertyName, out JsonNode? propValue))
            {
                string? actualValue = propValue?.ToString();
                actualValue
                    .Should()
                    .Be(
                        expectedValue,
                        $"Collection item property '{propertyName}' at index {index} should be '{expectedValue}' but was '{actualValue}'"
                    );
            }
            else
            {
                throw new AssertionException(
                    $"Collection item at index {index} does not have property '{propertyName}'. Item: {item}"
                );
            }
        }
        else
        {
            throw new AssertionException(
                $"Collection '{collectionName}' not found in response: {responseBody}"
            );
        }
    }

    /// <summary>
    /// Verifies that the collection has a specific count.
    /// </summary>
    [Then(@"the ""([^""]*)"" collection should have (\d+) items?")]
    public async Task ThenTheCollectionShouldHaveItems(string collectionName, int expectedCount)
    {
        string responseBody = await GetCurrentApiResponse().TextAsync();
        JsonNode responseJson = JsonNode.Parse(responseBody)!;

        JsonObject rootObject = responseJson is JsonArray jsonArray
            ? jsonArray[0]!.AsObject()
            : responseJson.AsObject();

        if (rootObject.TryGetPropertyValue(collectionName, out JsonNode? collectionNode))
        {
            JsonArray collection = collectionNode!.AsArray();
            collection
                .Count.Should()
                .Be(
                    expectedCount,
                    $"Collection '{collectionName}' should have {expectedCount} items but has {collection.Count}"
                );
        }
        else
        {
            if (expectedCount == 0)
            {
                // Collection not present is equivalent to empty
                return;
            }

            throw new AssertionException(
                $"Collection '{collectionName}' not found in response: {responseBody}"
            );
        }
    }

    #endregion

    #region Helper Methods

    private static string[] ParseCommaSeparatedProfiles(string profileNames)
    {
        return profileNames.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToArray();
    }

    private async Task ExecutePostRequest(string url, string body)
    {
        _logger.log.Information($"POST url: {url}");
        _logger.log.Information($"POST body: {body}");

        _id = string.Empty;
        _location = string.Empty;

        // Build headers, including Content-Type for multi-profile applications
        var headers = GetHeadersForPost(url);

        SetCurrentApiResponse(
            await _playwrightContext.ApiRequestContext?.PostAsync(
                url,
                new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers }
            )!
        );

        string responseBody = await _apiResponse.TextAsync();
        _logger.log.Information($"Response status: {_apiResponse.Status}");
        _logger.log.Information($"Response body: {responseBody}");

        // The shared setup POST step should reliably seed data across profile scenarios.
        // If profile-assigned auth rejects the write due missing/invalid profile content type,
        // retry once with a non-profile seed token.
        if (ShouldRetryWithSeedToken(_apiResponse.Status, responseBody))
        {
            _logger.log.Information(
                "Retrying setup POST with non-profile seed token after profile policy rejection."
            );

            string seedToken = await GetTokenForSeedData();
            var seedHeaders = new List<KeyValuePair<string, string>>
            {
                new("Authorization", $"Bearer {seedToken}"),
                new("Content-Type", "application/json"),
            };

            SetCurrentApiResponse(
                await _playwrightContext.ApiRequestContext?.PostAsync(
                    url,
                    new() { DataByte = System.Text.Encoding.UTF8.GetBytes(body), Headers = seedHeaders }
                )!
            );

            responseBody = await _apiResponse.TextAsync();
            _logger.log.Information($"Retry response status: {_apiResponse.Status}");
            _logger.log.Information($"Retry response body: {responseBody}");
        }

        ExtractIdFromResponse();

        if (_apiResponse.Status is 200 or 201 && string.IsNullOrWhiteSpace(_id))
        {
            _logger.log.Warning(
                "Successful setup POST to {Url} did not return a Location header; later '{id}' substitutions will be unavailable for this scenario.",
                url
            );
        }
    }

    private static bool ShouldRetryWithSeedToken(int statusCode, string responseBody)
    {
        if (statusCode is not 403 and not 415)
        {
            return false;
        }

        return responseBody.Contains(
                "urn:ed-fi:api:security:data-policy:incorrect-usage",
                StringComparison.OrdinalIgnoreCase
            )
            || responseBody.Contains(
                "urn:ed-fi:api:profile:invalid-profile-usage",
                StringComparison.OrdinalIgnoreCase
            )
            || responseBody.Contains(
                "profile-specific content types is required",
                StringComparison.OrdinalIgnoreCase
            )
            || responseBody.Contains(
                "specified by the content type in the 'Content-Type' header is not supported by this host",
                StringComparison.OrdinalIgnoreCase
            );
    }

    private void ExtractIdFromResponse()
    {
        if (_apiResponse.Headers.TryGetValue("location", out string? value))
        {
            _location = value;
            string[] segments = _location.Split('/');
            _id = segments[^1];
            _scenarioContext[IdContextKey] = _id;

            // Only add to scenario variables if not already defined (first POST).
            // Subsequent POSTs update the instance field but don't overwrite the scenario variable.
            if (!_scenarioVariables.VariableByName.TryGetValue("id", out _))
            {
                _scenarioVariables.Add("id", _id);
            }
        }
    }

    private static string AddDataPrefixIfNecessary(string input)
    {
        if (input == "/")
        {
            return input;
        }

        input = input.StartsWith('/') ? input[1..] : input;
        input = input.StartsWith("metadata") ? input : $"data/{input}";

        return input;
    }

    private IAPIResponse GetCurrentApiResponse()
    {
        if (
            _scenarioContext.TryGetValue(ApiResponseContextKey, out object? apiResponseObject)
            && apiResponseObject is IAPIResponse apiResponse
        )
        {
            return apiResponse;
        }

        return _apiResponse;
    }

    private void SetCurrentApiResponse(IAPIResponse apiResponse)
    {
        _apiResponse = apiResponse;
        _scenarioContext[ApiResponseContextKey] = apiResponse;
    }

    private string GetCurrentId()
    {
        if (
            string.IsNullOrWhiteSpace(_id)
            && _scenarioContext.TryGetValue(IdContextKey, out object? idObject)
            && idObject is string currentId
            && !string.IsNullOrWhiteSpace(currentId)
        )
        {
            _id = currentId;
        }

        return _id;
    }

    private string GetResponseHeaderValue(string headerName)
    {
        IAPIResponse apiResponse = GetCurrentApiResponse();

        string? actualHeaderKey = apiResponse.Headers.Keys.FirstOrDefault(k =>
            k.Equals(headerName, StringComparison.OrdinalIgnoreCase)
        );

        actualHeaderKey.Should().NotBeNull($"Response should include header '{headerName}'");

        return apiResponse.Headers[actualHeaderKey!];
    }

    private List<KeyValuePair<string, string>> GetWritableProfileHeaders(
        string profileName,
        string resourceName,
        string? ifMatch = null
    )
    {
        string contentType =
            $"application/vnd.ed-fi.{resourceName.ToLowerInvariant()}.{profileName.ToLowerInvariant()}.writable+json";

        _logger.log.Information($"Content-Type header: {contentType}");

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Authorization", _dmsToken),
            new("Content-Type", contentType),
        };

        if (ifMatch is not null)
        {
            _logger.log.Information($"If-Match header: {ifMatch}");
            headers.Add(new("If-Match", ifMatch));
        }

        return headers;
    }

    /// <summary>
    /// Gets headers for POST requests, including Content-Type for multi-profile applications.
    /// When an application has multiple profiles assigned, DMS requires a Content-Type header
    /// specifying which profile's WriteContentType to use.
    /// </summary>
    private List<KeyValuePair<string, string>> GetHeadersForPost(string url)
    {
        var headers = new List<KeyValuePair<string, string>> { new("Authorization", _dmsToken) };

        // Add profile Content-Type when a profile covers the resource
        if (
            _scenarioContext.TryGetValue("assignedProfiles", out object? profilesObj)
            && profilesObj is string[] profiles
            && profiles.Length > 1
        )
        {
            // Extract resource name from URL (e.g., "data/ed-fi/schools" -> "school")
            string resourceName = ExtractResourceNameFromUrl(url);

            string? matchingProfile = Array.Find(
                profiles,
                profile => ProfileCoversResource(profile, resourceName)
            );

            if (!string.IsNullOrWhiteSpace(matchingProfile))
            {
                string contentType =
                    $"application/vnd.ed-fi.{resourceName.ToLowerInvariant()}.{matchingProfile.ToLowerInvariant()}.writable+json";

                _logger.log.Information($"Profile POST - Content-Type: {contentType}");
                headers.Add(new("Content-Type", contentType));
            }
        }

        // Default to baseline JSON when no profile-specific content type applies, so write
        // requests are not rejected as unsupported media type (DMS-1224). Without an explicit
        // Content-Type, Playwright sends application/octet-stream for string bodies.
        if (!headers.Exists(header => header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
        {
            headers.Add(new("Content-Type", "application/json"));
        }

        return headers;
    }

    /// <summary>
    /// Extracts the singular resource name from a URL path.
    /// E.g., "data/ed-fi/schools" -> "school"
    /// </summary>
    private static string ExtractResourceNameFromUrl(string url)
    {
        string[] segments = url.Split('/');
        string pluralName = segments[^1].Split('?')[0]; // Handle query strings

        return SingularizeResourceName(pluralName);
    }

    private static Dictionary<string, HashSet<string>> BuildProfileCoverageByName()
    {
        var coverage = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach ((string Name, string Xml) profile in ProfileDefinitions.AllProfiles)
        {
            XDocument doc = XDocument.Parse(profile.Xml);
            IEnumerable<XElement> profileElements =
                doc.Root?.Name.LocalName == "Profile" ? [doc.Root] : doc.Root?.Elements("Profile") ?? [];

            foreach (XElement profileElement in profileElements)
            {
                string profileName = profileElement.Attribute("name")?.Value ?? profile.Name;

                if (!coverage.TryGetValue(profileName, out HashSet<string>? resources))
                {
                    resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    coverage[profileName] = resources;
                }

                foreach (XElement resourceElement in profileElement.Elements("Resource"))
                {
                    string? resourceName = resourceElement.Attribute("name")?.Value;
                    if (!string.IsNullOrWhiteSpace(resourceName))
                    {
                        resources.Add(resourceName.ToLowerInvariant());
                    }
                }
            }
        }

        return coverage;
    }

    private static bool ProfileCoversResource(string profileName, string resourceName)
    {
        if (_profileCoverageByName.Value.TryGetValue(profileName, out HashSet<string>? resources))
        {
            return resources.Contains(resourceName);
        }

        return false;
    }

    #endregion

    #region Metadata Specification Validation Steps

    [Then(@"the metadata specifications should include sections ""([^""]*)""")]
    public async Task ThenTheMetadataSpecificationsShouldIncludeSections(string sectionsCsv)
    {
        JsonArray sections = await GetMetadataSpecificationSectionsAsync();
        var actualSectionNames = sections
            .Select(node => node as JsonObject)
            .Where(obj => obj is not null)
            .Select(obj => obj!["name"]?.GetValue<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string expected in SplitCommaSeparatedValues(sectionsCsv))
        {
            actualSectionNames
                .Should()
                .Contain(expected, $"Metadata specifications should include section '{expected}'");
        }
    }

    [Then(@"the metadata specifications should include a profile entry for ""([^""]*)""")]
    public async Task ThenTheMetadataSpecificationsShouldIncludeProfileEntryFor(string profileName)
    {
        JsonArray sections = await GetMetadataSpecificationSectionsAsync();
        JsonObject? profileSection = sections
            .Select(node => node as JsonObject)
            .FirstOrDefault(obj =>
                obj is not null
                && string.Equals(
                    obj!["prefix"]?.GetValue<string>(),
                    "Profiles",
                    StringComparison.OrdinalIgnoreCase
                )
                && string.Equals(
                    obj!["name"]?.GetValue<string>(),
                    profileName,
                    StringComparison.OrdinalIgnoreCase
                )
            );

        profileSection
            .Should()
            .NotBeNull($"Metadata specifications should include a profile entry for '{profileName}'");

        string? endpointUri = profileSection?["endpointUri"]?.GetValue<string>();
        endpointUri.Should().NotBeNull($"Profile entry for '{profileName}' should include an endpointUri");

        string expectedPath = BuildProfileResourcesSpecPath(profileName);
        endpointUri!
            .Should()
            .Contain(expectedPath, $"Profile entry for '{profileName}' should reference its resources spec");
    }

    private static IEnumerable<string> SplitCommaSeparatedValues(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .Where(value => !string.IsNullOrEmpty(value));

    private async Task<JsonArray> GetMetadataSpecificationSectionsAsync()
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? rootNode = JsonNode.Parse(responseBody);
        rootNode.Should().NotBeNull("Metadata specifications response should be valid JSON");

        rootNode
            .Should()
            .BeOfType<JsonArray>(
                $"Metadata specifications response should be a JSON array but was {rootNode?.GetType().Name ?? "null"}"
            );

        return (JsonArray)rootNode!;
    }

    private static string BuildProfileResourcesSpecPath(string profileName) =>
        $"/metadata/specifications/profiles/{Uri.EscapeDataString(profileName)}/resources-spec.json";

    #endregion

    #region OpenAPI Specification Validation Steps

    /// <summary>
    /// Validates that the OpenAPI spec contains a specific path.
    /// </summary>
    [Then(@"the OpenAPI spec should contain path ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecShouldContainPath(string path)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonObject? paths = spec!["paths"] as JsonObject;
        paths.Should().NotBeNull("OpenAPI spec should have paths section");

        paths!
            .Any(kvp => string.Equals(kvp.Key, path, StringComparison.OrdinalIgnoreCase))
            .Should()
            .BeTrue($"OpenAPI spec should contain path '{path}'");
    }

    /// <summary>
    /// Validates that the OpenAPI spec does not contain a specific path.
    /// </summary>
    [Then(@"the OpenAPI spec should not contain path ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecShouldNotContainPath(string path)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonObject? paths = spec!["paths"] as JsonObject;
        paths.Should().NotBeNull("OpenAPI spec should have paths section");

        paths!
            .Any(kvp => string.Equals(kvp.Key, path, StringComparison.OrdinalIgnoreCase))
            .Should()
            .BeFalse($"OpenAPI spec should not contain path '{path}'");
    }

    /// <summary>
    /// Validates that the OpenAPI spec contains a specific schema.
    /// </summary>
    [Then(@"the OpenAPI spec should contain schema ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecShouldContainSchema(string schemaName)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonObject? schemas = spec!["components"]?["schemas"] as JsonObject;
        schemas.Should().NotBeNull("OpenAPI spec should have components.schemas section");

        schemas!
            .Any(kvp => string.Equals(kvp.Key, schemaName, StringComparison.OrdinalIgnoreCase))
            .Should()
            .BeTrue($"OpenAPI spec should contain schema '{schemaName}'");
    }

    /// <summary>
    /// Validates that the OpenAPI spec does not contain a specific schema.
    /// </summary>
    [Then(@"the OpenAPI spec should not contain schema ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecShouldNotContainSchema(string schemaName)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonObject? schemas = spec!["components"]?["schemas"] as JsonObject;
        schemas.Should().NotBeNull("OpenAPI spec should have components.schemas section");

        schemas!
            .Any(kvp => string.Equals(kvp.Key, schemaName, StringComparison.OrdinalIgnoreCase))
            .Should()
            .BeFalse($"OpenAPI spec should not contain schema '{schemaName}'");
    }

    /// <summary>
    /// Validates that the OpenAPI spec contains a specific tag.
    /// </summary>
    [Then(@"the OpenAPI spec should contain tag ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecShouldContainTag(string tagName)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonArray? tags = spec!["tags"] as JsonArray;
        tags.Should().NotBeNull("OpenAPI spec should have tags section");

        bool tagExists = tags!.Any(t =>
            t?["name"]?.GetValue<string>().Equals(tagName, StringComparison.OrdinalIgnoreCase) == true
        );
        tagExists.Should().BeTrue($"OpenAPI spec should contain tag '{tagName}'");
    }

    /// <summary>
    /// Validates that the OpenAPI spec does not contain a specific tag.
    /// </summary>
    [Then(@"the OpenAPI spec should not contain tag ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecShouldNotContainTag(string tagName)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonArray? tags = spec!["tags"] as JsonArray;
        tags.Should().NotBeNull("OpenAPI spec should have tags section");

        bool tagExists = tags!.Any(t =>
            t?["name"]?.GetValue<string>().Equals(tagName, StringComparison.OrdinalIgnoreCase) == true
        );
        tagExists.Should().BeFalse($"OpenAPI spec should not contain tag '{tagName}'");
    }

    /// <summary>
    /// Validates that a specific path has a specific operation in the OpenAPI spec.
    /// </summary>
    [Then(@"the OpenAPI spec path ""([^""]*)"" should have operation ""([^""]*)""")]
    public async Task ThenTheOpenApiSpecPathShouldHaveOperation(string path, string operation)
    {
        string responseBody = await _apiResponse.TextAsync();
        JsonNode? spec = JsonNode.Parse(responseBody);
        spec.Should().NotBeNull("OpenAPI spec should be returned");

        JsonObject? paths = spec!["paths"] as JsonObject;
        paths.Should().NotBeNull("OpenAPI spec should have paths section");

        JsonObject? pathObj = paths![path] as JsonObject;
        pathObj.Should().NotBeNull($"Path '{path}' should exist in OpenAPI spec");

        pathObj!
            .ContainsKey(operation.ToLowerInvariant())
            .Should()
            .BeTrue($"Path '{path}' should have {operation.ToUpperInvariant()} operation");
    }

    /// <summary>
    /// Makes a GET request.
    /// </summary>
    [When(@"a GET request is made to ""([^""]*)""")]
    [Scope(Feature = "Profile OpenAPI Specification Filtering")]
    public async Task WhenAGETRequestIsMadeTo(string url)
    {
        await WhenAGETRequestIsMadeToWithoutProfileHeader(url);
    }

    #endregion
}
