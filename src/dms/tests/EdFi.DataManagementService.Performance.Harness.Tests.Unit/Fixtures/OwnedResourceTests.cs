// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Fixtures;

[TestFixture]
public class Given_A_Resource_Made_From_Another
{
    private readonly List<string> _released = [];

    [SetUp]
    public void Setup() => _released.Clear();

    [Test]
    public async Task It_releases_only_the_old_one_when_all_goes_well()
    {
        Resource made = new(_released, "new");

        Resource result = await OwnedResource.ReplaceAsync(new Resource(_released, "old"), () =>
            Task.FromResult(made)
        );

        result.Should().BeSameAs(made);
        _released.Should().Equal("old");
    }

    [Test]
    public async Task It_releases_the_new_one_too_when_the_old_one_cannot_be_released()
    {
        await FluentActions
            .Awaiting(() => Replace(oldFailure: "old", newFailure: null))
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("old");

        _released.Should().Equal("old", "new");
    }

    [Test]
    public async Task It_reports_both_failures_when_neither_can_be_released()
    {
        (
            await FluentActions
                .Awaiting(() => Replace(oldFailure: "old", newFailure: "new"))
                .Should()
                .ThrowAsync<AggregateException>()
        )
            .Which.InnerExceptions.Select(exception => exception.Message)
            .Should()
            .Equal("old", "new");

        _released.Should().Equal("old", "new");
    }

    [Test]
    public async Task It_releases_the_old_one_when_the_new_one_cannot_be_made()
    {
        await FluentActions
            .Awaiting(() => FailToReplace(oldFailure: null))
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("make");

        _released.Should().Equal("old");
    }

    [Test]
    public async Task It_reports_both_failures_when_the_old_one_cannot_be_released_either()
    {
        (
            await FluentActions
                .Awaiting(() => FailToReplace(oldFailure: "old"))
                .Should()
                .ThrowAsync<AggregateException>()
        )
            .Which.InnerExceptions.Select(exception => exception.Message)
            .Should()
            .Equal("make", "old");

        _released.Should().Equal("old");
    }

    private Task<Resource> FailToReplace(string? oldFailure) =>
        OwnedResource.ReplaceAsync<Resource>(new Resource(_released, "old", oldFailure), () =>
            throw new InvalidOperationException("make")
        );

    private Task<Resource> Replace(string? oldFailure, string? newFailure) =>
        OwnedResource.ReplaceAsync(new Resource(_released, "old", oldFailure), () =>
            Task.FromResult(new Resource(_released, "new", newFailure))
        );

    private sealed class Resource(List<string> released, string name, string? failure = null)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            released.Add(name);
            return failure is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(new InvalidOperationException(failure));
        }
    }
}
