// <copyright file="BoundedRatioSamplerTests.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Tests.Operations.Resilience.CircuitBreaker;

using System;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;
using Shouldly;
using Xunit;

public class BoundedRatioSamplerTests
{
    [Fact]
    public void Add_WhenWindowIsNotDivisibleIntoClockTicks_ExpiresWithinOneBucketWidth()
    {
        // Arrange
        long timestamp = 0;

        // ReSharper disable once AccessToModifiedClosure
        var sampler = new BoundedRatioSampler(TimeSpan.FromMilliseconds(128_001), () => timestamp, 128);

        sampler.Add(true);

        // Act
        timestamp = 16_514;
        sampler.Add(false);

        // Assert
        sampler.SampleCount.ShouldBe(1);
        sampler.FailureCount.ShouldBe(0);
    }

    [Fact]
    public void Add_WhenOldestBucketOverlapsWindow_RetainsItForAtMostOneBucketWidth()
    {
        // Arrange
        long timestamp = 0;

        // ReSharper disable once AccessToModifiedClosure
        var sampler = new BoundedRatioSampler(
            TimeSpan.FromSeconds(128),
            () => timestamp,
            timestampFrequency: 128);

        sampler.Add(false);

        // Act
        timestamp = 16_511;
        sampler.Add(true);

        // Assert
        sampler.SampleCount.ShouldBe(2);
        sampler.FailureCount.ShouldBe(1);

        // The sample at time zero is outside the 128-second window but remains in the overlapping bucket.
        // Act
        timestamp = 16_512;

        sampler.Add(false);

        // Assert
        sampler.SampleCount.ShouldBe(2);
        sampler.FailureCount.ShouldBe(1);
    }

    [Fact]
    public void Add_WhenIdleForMoreThanTheWindow_ExpiresAllPreviousSamples()
    {
        // Arrange
        long timestamp = 0;

        // ReSharper disable once AccessToModifiedClosure
        var sampler = new BoundedRatioSampler(
            TimeSpan.FromSeconds(128),
            () => timestamp,
            timestampFrequency: 128);

        sampler.Add(true);

        // Act
        timestamp = 50_000;

        sampler.Add(false);

        // Assert
        sampler.SampleCount.ShouldBe(1);
        sampler.FailureCount.ShouldBe(0);
    }

    [Fact]
    public void Add_WhenManySamplesShareBuckets_UsesFixedStorage()
    {
        // Arrange
        var sampler = new BoundedRatioSampler(TimeSpan.FromSeconds(30));

        // Act
        for (var index = 0; index < 100_000; index++)
        {
            sampler.Add(index % 10 == 0);
        }

        // Assert
        sampler.StorageCapacity.ShouldBe(129);
        sampler.SampleCount.ShouldBe(100_000);
        sampler.FailureCount.ShouldBe(10_000);

        // Act
        sampler.Clear();

        // Assert
        sampler.SampleCount.ShouldBe(0);
        sampler.FailureCount.ShouldBe(0);
    }
}
