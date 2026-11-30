// <copyright file="BoundedRatioSampler.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;

using System.Diagnostics;

internal sealed class BoundedRatioSampler
{
    private const int BucketCount = 129;
    private const int BucketSubdivisions = 128;

    private readonly Bucket[] buckets = new Bucket[BucketCount];
    private readonly Func<long> timestampProvider;
    private readonly Int128 bucketDivisor;
    private Int128 latestBucket;
    private bool hasLatestBucket;

    public BoundedRatioSampler(
        TimeSpan samplingDuration,
        Func<long>? timestampProvider = null,
        long? timestampFrequency = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(samplingDuration, TimeSpan.Zero);

        var frequency = timestampFrequency ?? Stopwatch.Frequency;

        if (frequency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        }

        bucketDivisor = (Int128)samplingDuration.Ticks * frequency;

        this.timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
    }

    public int StorageCapacity => buckets.Length;

    public long SampleCount { get; private set; }

    public long FailureCount { get; private set; }

    public void Clear()
    {
        ClearAllBuckets();
        latestBucket = 0;
        hasLatestBucket = false;
    }

    public void Add(bool failure)
    {
        var timestamp = timestampProvider();
        var scaledTimestamp = (Int128)timestamp * TimeSpan.TicksPerSecond * BucketSubdivisions;
        var currentBucket = scaledTimestamp / bucketDivisor;

        if (scaledTimestamp < 0 && scaledTimestamp % bucketDivisor != 0)
        {
            currentBucket--;
        }

        if (hasLatestBucket && currentBucket < latestBucket)
        {
            currentBucket = latestBucket;
        }

        AdvanceTo(currentBucket);

        ref var bucket = ref buckets[GetSlotIndex(currentBucket)];

        if (!bucket.IsInitialized || bucket.Index != currentBucket)
        {
            ClearBucket(ref bucket);
            bucket.Index = currentBucket;
            bucket.IsInitialized = true;
        }

        bucket.Samples++;
        SampleCount++;

        // ReSharper disable once InvertIf
        if (failure)
        {
            bucket.Failures++;
            FailureCount++;
        }
    }

    private void AdvanceTo(Int128 currentBucket)
    {
        if (!hasLatestBucket)
        {
            latestBucket = currentBucket;
            hasLatestBucket = true;

            return;
        }

        if (currentBucket <= latestBucket)
        {
            return;
        }

        if (currentBucket - latestBucket >= BucketCount)
        {
            ClearAllBuckets();
        }
        else
        {
            var oldestRetainedBucket = currentBucket - (BucketCount - 1);

            for (var bucketIndex = latestBucket + 1; bucketIndex <= currentBucket; bucketIndex++)
            {
                ref var bucket = ref buckets[GetSlotIndex(bucketIndex)];

                if (bucket.IsInitialized && bucket.Index < oldestRetainedBucket)
                {
                    ClearBucket(ref bucket);
                }
            }
        }

        latestBucket = currentBucket;
    }

    private void ClearAllBuckets()
    {
        for (var index = 0; index < buckets.Length; index++)
        {
            ref var bucket = ref buckets[index];

            ClearBucket(ref bucket);
        }
    }

    private void ClearBucket(ref Bucket bucket)
    {
        if (!bucket.IsInitialized)
        {
            return;
        }

        SampleCount -= bucket.Samples;
        FailureCount -= bucket.Failures;
        bucket = default;
    }

    private int GetSlotIndex(Int128 bucketIndex)
    {
        var slotIndex = bucketIndex % buckets.Length;

        return (int)(slotIndex < 0 ? slotIndex + buckets.Length : slotIndex);
    }

    private struct Bucket
    {
        public Int128 Index { get; set; }

        public long Samples { get; set; }

        public long Failures { get; set; }

        public bool IsInitialized { get; set; }
    }
}
