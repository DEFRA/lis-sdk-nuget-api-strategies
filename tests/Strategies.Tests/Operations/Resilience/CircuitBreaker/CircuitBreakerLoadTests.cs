// <copyright file="CircuitBreakerLoadTests.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Tests.Operations.Resilience.CircuitBreaker;

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;
using Shouldly;
using Xunit;

public class CircuitBreakerLoadTests
{
    [Fact]
    public async Task ExecuteAsync_WithConcurrentRateControlledLoad_CompletesWithoutUnexpectedRejections()
    {
        // Arrange
        const int workers = 8;
        const int requestsPerWorker = 1_000;
        const int intervalMilliseconds = 10;

        var state = new CircuitBreakerState(
            new CircuitBreakerConfiguration(
                ConsecutiveThreshold: null,
                FailureRatio: 1,
                MinimumThroughput: 1_000_000,
                SamplingDuration: TimeSpan.FromSeconds(30),
                BreakDuration: TimeSpan.FromSeconds(1)));

        var latencies = new double[workers * requestsPerWorker];
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var managedBefore = GC.GetTotalMemory(false);
        using var process = Process.GetCurrentProcess();
        var workingSetBefore = process.WorkingSet64;
        var stopwatch = Stopwatch.StartNew();

        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
        {
            await start.Task;

            for (var index = 0; index < requestsPerWorker; index++)
            {
                var due = TimeSpan.FromMilliseconds(index * intervalMilliseconds);
                var delay = due - stopwatch.Elapsed;

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, TestContext.Current.CancellationToken);
                }

                var started = Stopwatch.GetTimestamp();

                var result = await state.ExecuteAsync(
                    async _ =>
                    {
                        await Task.Yield();
                        return index;
                    },
                    (_, _) => true,
                    value => value % 10 == 0,
                    CircuitBreakerLifecycleCallbacks.Empty,
                    CancellationToken.None);

                result.IsCircuitRejection.ShouldBeFalse();
                result.GetResultOrThrow().ShouldBe(index);

                latencies[(worker * requestsPerWorker) + index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        })).ToArray();

        // Act & Assert
        start.SetResult(true);
        await Task.WhenAll(tasks);
        stopwatch.Stop();
        process.Refresh();

        var managedAfter = GC.GetTotalMemory(false);
        var workingSetAfter = process.WorkingSet64;

        Array.Sort(latencies);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"target=800 requests/s; requests={latencies.Length}; elapsed={stopwatch.Elapsed.TotalSeconds:F2}s; " +
            $"observed={latencies.Length / stopwatch.Elapsed.TotalSeconds:F1}/s; " +
            $"latency p50={latencies[latencies.Length / 2]:F3}ms p95={latencies[(latencies.Length * 95) / 100]:F3}ms " +
            $"p99={latencies[(latencies.Length * 99) / 100]:F3}ms; " +
            $"managed-before={managedBefore} managed-after={managedAfter}; " +
            $"working-set-before={workingSetBefore} working-set-after={workingSetAfter}; " +
            $"os={Environment.OSVersion}; runtime={Environment.Version}; cpus={Environment.ProcessorCount}");
    }
}
