// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Pipeline;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Pipeline;

[TestFixture]
[Parallelizable]
public class VersionedLazyTests
{
    [TestFixture]
    [Parallelizable]
    public class BasicFunctionalityTests
    {
        [Test]
        public void Value_FirstAccess_CallsFactory()
        {
            // Arrange
            var factoryCalled = false;
            var versionedLazy = new VersionedLazy<string>(
                () =>
                {
                    factoryCalled = true;
                    return "test value";
                },
                () => Guid.NewGuid()
            );

            // Act
            var value = versionedLazy.Value;

            // Assert
            factoryCalled.Should().BeTrue();
            value.Should().Be("test value");
        }

        [Test]
        public void Value_SameVersion_ReturnsCachedValue()
        {
            // Arrange
            var callCount = 0;
            var version = Guid.NewGuid();
            var versionedLazy = new VersionedLazy<string>(
                () =>
                {
                    callCount++;
                    return $"value {callCount}";
                },
                () => version
            );

            // Act
            var value1 = versionedLazy.Value;
            var value2 = versionedLazy.Value;
            var value3 = versionedLazy.Value;

            // Assert
            callCount.Should().Be(1, "factory should only be called once");
            value1.Should().Be("value 1");
            value2.Should().Be("value 1");
            value3.Should().Be("value 1");
        }

        [Test]
        public void Value_DifferentVersion_RecreatesValue()
        {
            // Arrange
            var callCount = 0;
            var currentVersion = Guid.NewGuid();
            var versionedLazy = new VersionedLazy<string>(
                () =>
                {
                    callCount++;
                    return $"value {callCount}";
                },
                () => currentVersion
            );

            // Act
            var value1 = versionedLazy.Value;
            currentVersion = Guid.NewGuid(); // Change version
            var value2 = versionedLazy.Value;
            currentVersion = Guid.NewGuid(); // Change version again
            var value3 = versionedLazy.Value;

            // Assert
            callCount.Should().Be(3, "factory should be called for each version change");
            value1.Should().Be("value 1");
            value2.Should().Be("value 2");
            value3.Should().Be("value 3");
        }

        [Test]
        public void Constructor_NullFactory_ThrowsArgumentNullException()
        {
            // Act & Assert
            var act = () => new VersionedLazy<string>(null!, () => Guid.NewGuid());
            act.Should().Throw<ArgumentNullException>().WithParameterName("valueFactory");
        }

        [Test]
        public void Constructor_NullVersionProvider_ThrowsArgumentNullException()
        {
            // Act & Assert
            var act = () => new VersionedLazy<string>(() => "test", null!);
            act.Should().Throw<ArgumentNullException>().WithParameterName("versionProvider");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class ThreadSafetyTests
    {
        [Test]
        public async Task It_shares_one_instance_across_concurrent_readers()
        {
            const int readerCount = 10;
            var failsafe = TimeSpan.FromSeconds(10);
            var version = Guid.NewGuid();
            var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int readers = 0;
            int factoryCalls = 0;
            var versionedLazy = new VersionedLazy<TestObject>(
                () =>
                {
                    int id = Interlocked.Increment(ref factoryCalls);
                    factoryEntered.TrySetResult();
                    release.Wait();
                    return new TestObject { Id = id };
                },
                () => version
            );

            TestObject Read()
            {
                if (Interlocked.Increment(ref readers) == readerCount)
                {
                    allReading.SetResult();
                }
                return versionedLazy.Value;
            }

            // These readers block synchronously on the factory lock. Give each its own thread
            // so even a single-core runner can start them all before releasing the factory.
            var reads = new Task<TestObject>[readerCount];
            try
            {
                for (int i = 0; i < readerCount; i++)
                {
                    reads[i] = Task.Factory.StartNew(
                        Read,
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    );
                }
                await Task.WhenAll(factoryEntered.Task, allReading.Task).WaitAsync(failsafe);
                reads.Should().OnlyContain(read => !read.IsCompleted);
                factoryCalls.Should().Be(1);
            }
            finally
            {
                release.Set();
            }

            var results = await Task.WhenAll(reads).WaitAsync(failsafe);
            factoryCalls.Should().Be(1);
            results
                .Should()
                .HaveCount(readerCount)
                .And.AllSatisfy(result => result.Should().BeSameAs(results[0]));
        }

        [Test]
        public void Value_FactoryThrows_PropagatesException()
        {
            // Arrange
            var versionedLazy = new VersionedLazy<string>(
                () => throw new InvalidOperationException("Factory failed"),
                () => Guid.NewGuid()
            );

            // Act & Assert
            var act = () => versionedLazy.Value;
            act.Should().Throw<InvalidOperationException>().WithMessage("Factory failed");
        }

        [Test]
        public void Value_FactoryThrowsThenSucceeds_RetriesOnVersionChange()
        {
            // Arrange
            var attemptCount = 0;
            var currentVersion = Guid.NewGuid();

            var versionedLazy = new VersionedLazy<string>(
                () =>
                {
                    attemptCount++;
                    if (attemptCount == 1)
                    {
                        throw new InvalidOperationException("First attempt fails");
                    }
                    return "success";
                },
                () => currentVersion
            );

            // Act & Assert
            var firstAct = () => versionedLazy.Value;
            firstAct.Should().Throw<InvalidOperationException>();

            // Change version
            currentVersion = Guid.NewGuid();

            // Should succeed on retry with new version
            var value = versionedLazy.Value;
            value.Should().Be("success");
            attemptCount.Should().Be(2);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class ComplexScenarioTests
    {
        [Test]
        public void Value_WithComplexObject_MaintainsObjectIdentity()
        {
            // Arrange
            var version = Guid.NewGuid();
            var complexObject = new ComplexTestObject
            {
                Id = 1,
                Name = "Test",
                Children = [new() { Id = 2, Name = "Child1" }, new() { Id = 3, Name = "Child2" }],
            };

            var versionedLazy = new VersionedLazy<ComplexTestObject>(() => complexObject, () => version);

            // Act
            var value1 = versionedLazy.Value;
            var value2 = versionedLazy.Value;

            // Modify the object
            value1.Children.Add(new ComplexTestObject { Id = 4, Name = "Child3" });

            // Assert
            value2.Children.Should().HaveCount(3, "modifications should be visible in all references");
            ReferenceEquals(value1, value2).Should().BeTrue("should return the same instance");
        }
    }

    private class TestObject
    {
        public int Id { get; set; }
    }

    private class ComplexTestObject
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<ComplexTestObject> Children { get; set; } = [];
    }
}
