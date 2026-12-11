// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.ResourceLoadOrder;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Validation;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Polly;

namespace EdFi.DataManagementService.Core.Tests.Unit;

[TestFixture]
public class ApiServiceJwtAuthenticationTests
{
    [Test]
    public void Should_Always_Include_JWT_Middleware()
    {
        // Arrange
        var services = new ServiceCollection();

        // Register JWT authentication options
        services.Configure<JwtAuthenticationOptions>(options => { });

        // Register JWT middleware and validation service
        services.AddTransient<JwtAuthenticationMiddleware>();
        services.AddTransient<IJwtValidationService>(sp => A.Fake<IJwtValidationService>());
        services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
            NullLogger<JwtAuthenticationMiddleware>.Instance
        );

        // Register DMS Instance Resolution services
        services.AddTransient<ResolveDataStoreMiddleware>();

        var fakeApplicationContextProvider = A.Fake<IApplicationContextProvider>();
        A.CallTo(() =>
                fakeApplicationContextProvider.GetApplicationByClientIdAsync(A<string>._, tenant: null)
            )
            .Returns(
                Task.FromResult<ApplicationContextResult>(
                    new ApplicationContextResult.Success(
                        new ApplicationContext(
                            Id: 1,
                            ApplicationId: 1,
                            ClientId: "test-client",
                            ClientUuid: Guid.NewGuid(),
                            DataStoreIds: [1],
                            CreatorOwnershipTokenId: null,
                            OwnershipTokenIds: []
                        )
                    )
                )
            );
        services.AddSingleton<IApplicationContextProvider>(fakeApplicationContextProvider);

        var fakeDataStoreProvider = A.Fake<IDataStoreProvider>();
        A.CallTo(() => fakeDataStoreProvider.GetById(A<long>._, A<string?>.Ignored))
            .Returns(
                new DataStore(
                    Id: 1,
                    DataStoreType: "Test",
                    Name: "Test Instance",
                    ConnectionString: "test-connection-string",
                    RouteContext: []
                )
            );
        services.AddSingleton<IDataStoreProvider>(fakeDataStoreProvider);

        var fakeDataStoreSelection = A.Fake<IDataStoreSelection>();
        A.CallTo(() => fakeDataStoreSelection.GetSelectedDataStore())
            .Returns(
                new DataStore(
                    Id: 1,
                    DataStoreType: "Test",
                    Name: "Test Instance",
                    ConnectionString: "test-connection-string",
                    RouteContext: []
                )
            );
        services.AddSingleton<IDataStoreSelection>(fakeDataStoreSelection);

        services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
            NullLogger<ResolveDataStoreMiddleware>.Instance
        );

        // Register Profile Resolution services
        services.AddTransient<ProfileResolutionMiddleware>();
        services.AddTransient<AssignedProfileGuardMiddleware>();
        services.AddTransient<ILogger<AssignedProfileGuardMiddleware>>(_ =>
            NullLogger<AssignedProfileGuardMiddleware>.Instance
        );
        var fakeProfileService = A.Fake<IProfileService>();
        A.CallTo(() =>
                fakeProfileService.ResolveProfileAsync(
                    A<ParsedProfileHeader?>._,
                    A<RequestMethod>._,
                    A<string>._,
                    A<string>._,
                    A<long>._,
                    A<string?>._
                )
            )
            .Returns(Task.FromResult(ProfileResolutionResult.NoProfileApplies()));
        services.AddSingleton<IProfileService>(fakeProfileService);
        services.AddTransient<ILogger<ProfileResolutionMiddleware>>(_ =>
            NullLogger<ProfileResolutionMiddleware>.Instance
        );

        // Register ValidateDatabaseFingerprintMiddleware and its dependencies
        var appSettingsOptions = Options.Create(
            new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
        );
        services.AddSingleton(appSettingsOptions);
        services.AddSingleton<IDatabaseFingerprintReader, NullDatabaseFingerprintReader>();
        services.AddSingleton(TimeProvider.System);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new CacheSettings());
        services.AddSingleton<DatabaseFingerprintProvider>();
        services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
        services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
            NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
        );

        TestHelper.AddResourceKeyValidationServices(services);

        var serviceProvider = services.BuildServiceProvider();

        // Create an instance of ApiService to test GetCommonInitialSteps
        var apiService = new ApiService(
            A.Fake<IApiSchemaProvider>(),
            A.Fake<IEffectiveApiSchemaProvider>(),
            A.Fake<IClaimSetProvider>(),
            A.Fake<IDocumentValidator>(),
            A.Fake<IEqualityConstraintValidator>(),
            A.Fake<IDecimalValidator>(),
            NullLogger<ApiService>.Instance,
            NullLoggerFactory.Instance,
            appSettingsOptions,
            ResiliencePipeline.Empty,
            A.Fake<ResourceLoadOrderCalculator>(),
            serviceProvider,
            A.Fake<IServiceScopeFactory>(),
            A.Fake<CachedClaimSetProvider>(),
            A.Fake<IResourceDependencyGraphMLFactory>(),
            A.Fake<IProfileService>(),
            new CircuitBreakerSettings(),
            TestHelper.CreateNoOpIdentityTenantSnapshot()
        );

        // Act - Use reflection to call the private GetCommonInitialSteps method
        var getCommonInitialStepsMethod = typeof(ApiService).GetMethod(
            "GetCommonInitialSteps",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        var steps = (List<IPipelineStep>)getCommonInitialStepsMethod!.Invoke(apiService, null)!;

        // Assert
        steps.Should().HaveCount(5); // RequestResponseLoggingMiddleware + CoreExceptionLoggingMiddleware + TenantValidationMiddleware + JwtAuthenticationMiddleware + ResolveDataStoreMiddleware
        steps[0].Should().BeOfType<RequestResponseLoggingMiddleware>();
        steps[1].Should().BeOfType<CoreExceptionLoggingMiddleware>();
        steps[2].Should().BeOfType<TenantValidationMiddleware>();
        steps[3].Should().BeOfType<JwtAuthenticationMiddleware>();
        steps[4].Should().BeOfType<ResolveDataStoreMiddleware>();
    }

    [Test]
    public void When_JWT_Middleware_Not_Registered_Should_Throw_On_Pipeline_Creation()
    {
        // Arrange
        var services = new ServiceCollection();

        // Register JWT authentication options
        services.Configure<JwtAuthenticationOptions>(options => { });

        // DO NOT register JWT middleware - this simulates misconfiguration

        var serviceProvider = services.BuildServiceProvider();

        // Create an instance of ApiService to test GetCommonInitialSteps
        var apiService = new ApiService(
            A.Fake<IApiSchemaProvider>(),
            A.Fake<IEffectiveApiSchemaProvider>(),
            A.Fake<IClaimSetProvider>(),
            A.Fake<IDocumentValidator>(),
            A.Fake<IEqualityConstraintValidator>(),
            A.Fake<IDecimalValidator>(),
            NullLogger<ApiService>.Instance,
            NullLoggerFactory.Instance,
            Options.Create(
                new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
            ),
            ResiliencePipeline.Empty,
            A.Fake<ResourceLoadOrderCalculator>(),
            serviceProvider,
            A.Fake<IServiceScopeFactory>(),
            A.Fake<CachedClaimSetProvider>(),
            A.Fake<IResourceDependencyGraphMLFactory>(),
            A.Fake<IProfileService>(),
            new CircuitBreakerSettings(),
            TestHelper.CreateNoOpIdentityTenantSnapshot()
        );

        // Act & Assert - Should throw InvalidOperationException
        var getCommonInitialStepsMethod = typeof(ApiService).GetMethod(
            "GetCommonInitialSteps",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        Action act = () => getCommonInitialStepsMethod!.Invoke(apiService, null);
        act.Should()
            .Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*JwtAuthenticationMiddleware*");
    }
}
