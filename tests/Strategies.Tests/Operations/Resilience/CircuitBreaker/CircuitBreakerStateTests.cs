// <copyright file="CircuitBreakerStateTests.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Tests.Operations.Resilience.CircuitBreaker;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;
using Polly.CircuitBreaker;
using Polly.Registry;
using Shouldly;
using Xunit;

public class CircuitBreakerStateTests
{
    private static readonly string[] OpenedHalfOpenedClosedNotifications =
    [
        "opened", "half-opened", "closed",
    ];

    private static readonly string[] OpenedHalfOpenedClosedOpenedNotifications =
    [
        "opened", "half-opened", "closed", "opened",
    ];

    private static readonly string[] OpenedHalfOpenedClosedOpenedHalfOpenedClosedNotifications =
    [
        "opened", "half-opened", "closed", "opened", "half-opened", "closed",
    ];

    private static readonly string[] OpenedNotification = ["opened"];

    private static readonly string[] OrderedLifecycleNotifications =
    [
        "opened-started", "opened-finished", "half-opened", "closed",
    ];

    [Fact]
    public async Task ExecuteAsync_WhenHealthy_AllowsMoreConcurrentCallsThanNotificationCapacity()
    {
        // Arrange
        var state = CreateState(consecutiveThreshold: 1, notificationCapacity: 3);
        var allStarted = NewCompletionSource<bool>();
        var release = NewCompletionSource<bool>();
        var started = 0;

        // Act
        var calls = Enumerable.Range(0, 8).Select(_ => ExecuteStateAsync(
            state,
            async _ =>
            {
                if (Interlocked.Increment(ref started) == 8)
                {
                    allStarted.TrySetResult(true);
                }

                await release.Task;
                return 1;
            },
            CancellationToken.None)).ToArray();

        try
        {
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        finally
        {
            release.TrySetResult(true);
        }

        // Assert
        (await Task.WhenAll(calls)).Length.ShouldBe(8);
    }

    [Fact]
    public async Task NotificationReservations_WhenCompetingWaitersObserveStateChange_ReleaseWithoutDeadlock()
    {
        // Arrange
        var saturated = NewCompletionSource<bool>();
        var stateChanged = NewCompletionSource<bool>();
        var dispatcher = new BoundedLifecycleNotificationDispatcher(
            (callback, _) => callback(),
            capacity: 3);

        using var initial = await dispatcher.ReserveAsync(
            3,
            stateChanged.Task,
            CancellationToken.None,
            () => saturated.TrySetResult(true));

        // Act
        var first = dispatcher.ReserveAsync(
            3,
            stateChanged.Task,
            CancellationToken.None,
            () => saturated.TrySetResult(true));
        var second = dispatcher.ReserveAsync(
            3,
            stateChanged.Task,
            CancellationToken.None,
            () => saturated.TrySetResult(true));

        await saturated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // ReSharper disable once DisposeOnUsingVariable
        initial!.Dispose();

        var winnerTask = await Task.WhenAny(first, second).WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        using var winner = await winnerTask;

        // Assert
        winner.ShouldNotBeNull();

        // Act
        stateChanged.TrySetResult(true);

        var other = ReferenceEquals(winnerTask, first) ? second : first;

        // Assert
        (await other.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task LifecycleNotifications_WhenOpeningSlotIsContended_ReleasesItAfterCallbackFailure()
    {
        // Arrange
        var stateChanged = NewCompletionSource<bool>();
        var firstCallbackStarted = NewCompletionSource<bool>();
        var releaseFirstCallback = NewCompletionSource<bool>();
        var secondCallbackCompleted = NewCompletionSource<bool>();
        var thirdCallbackCompleted = NewCompletionSource<bool>();
        var dispatcher = new BoundedLifecycleNotificationDispatcher((callback, _) => callback(), capacity: 3);

        // Act
        dispatcher.Enqueue(
            () =>
            {
                firstCallbackStarted.SetResult(true);
                releaseFirstCallback.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException("first callback failure");
            },
            reservation: null,
            preferOpeningCapacity: true).ShouldBeTrue();

        var dispatchTask = Task.Run(dispatcher.Dispatch, TestContext.Current.CancellationToken);

        await firstCallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        using var fallbackReservation = await dispatcher.ReserveAsync(1, stateChanged.Task, CancellationToken.None);
        fallbackReservation.ShouldNotBeNull();

        dispatcher.Enqueue(
            () => secondCallbackCompleted.SetResult(true),
            fallbackReservation,
            preferOpeningCapacity: true).ShouldBeFalse();

        releaseFirstCallback.SetResult(true);

        await secondCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var shouldDispatch = dispatcher.Enqueue(
            () => thirdCallbackCompleted.SetResult(true),
            reservation: null,
            preferOpeningCapacity: true);

        if (shouldDispatch)
        {
            dispatcher.Dispatch();
        }

        await thirdCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await dispatchTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        thirdCallbackCompleted.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_WhenConcurrentCallsCompleteWithMixedOutcomes_ResetsConsecutiveFailures()
    {
        // Arrange
        var state = CreateState(consecutiveThreshold: 2);
        var firstStarted = NewCompletionSource<bool>();
        var releaseFirst = NewCompletionSource<bool>();
        var secondStarted = NewCompletionSource<bool>();
        var releaseSecond = NewCompletionSource<bool>();

        var first = ExecuteStateAsync<int>(
            state,
            async _ =>
            {
                firstStarted.SetResult(true);
                await releaseFirst.Task;
                throw new InvalidOperationException("first failure");
            },
            CancellationToken.None);

        var second = ExecuteStateAsync(
            state,
            async _ =>
            {
                secondStarted.SetResult(true);
                await releaseSecond.Task;
                return 42;
            },
            CancellationToken.None);

        await Task.WhenAll(firstStarted.Task, secondStarted.Task);

        // Act
        releaseFirst.SetResult(true);

        await Should.ThrowAsync<InvalidOperationException>(() => first);

        releaseSecond.SetResult(true);

        (await second).ShouldBe(42);

        // Assert
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state));
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state));
        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_WhenAdmittedCallCompletesAfterCircuitOpens_DoesNotChangeNewGeneration()
    {
        // Arrange
        var state = CreateState(consecutiveThreshold: 1);
        var started = NewCompletionSource<bool>();
        var release = NewCompletionSource<bool>();

        var slowCall = ExecuteStateAsync(
            state,
            async _ =>
            {
                started.SetResult(true);
                await release.Task;
                return 7;
            },
            CancellationToken.None);

        await started.Task;

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state));

        release.SetResult(true);

        (await slowCall).ShouldBe(7);

        // Assert
        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_WhenHalfOpen_AdmitsOnlyOneProbeAndClosesAfterSuccessfulProbe()
    {
        // Arrange
        var halfOpenCalls = 0;
        var closedCalls = 0;

        var state = CreateState(
            consecutiveThreshold: 1,
            breakDuration: TimeSpan.Zero);

        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state));

        var probeStarted = NewCompletionSource<bool>();
        var releaseProbe = NewCompletionSource<bool>();

        var probe = ExecuteStateAsync(
            state,
            async _ =>
            {
                probeStarted.SetResult(true);
                await releaseProbe.Task;
                return 9;
            },
            CancellationToken.None,
            lifecycleCallbacks: CreateLifecycleCallbacks(
                onClosed: _ => closedCalls++,
                onHalfOpened: _ => halfOpenCalls++));

        await probeStarted.Task;

        // Act
        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None));

        releaseProbe.SetResult(true);

        // Assert
        (await probe).ShouldBe(9);

        halfOpenCalls.ShouldBe(1);

        closedCalls.ShouldBe(1);

        (await ExecuteStateAsync(state, _ => Task.FromResult(10), CancellationToken.None)).ShouldBe(10);
    }

    [Fact]
    public async Task ExecuteAsync_WhenHalfOpenProbeIsCancelled_ReopensWithoutCountingRecovery()
    {
        // Arrange
        var openedCalls = 0;
        var halfOpenedCalls = 0;

        var state = CreateState(
            consecutiveThreshold: 1,
            breakDuration: TimeSpan.Zero);

        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (_, _, _) => openedCalls++)));

        using var cancellationSource = new CancellationTokenSource();

        var probeStarted = NewCompletionSource<bool>();

        var probe = ExecuteStateAsync(
            state,
            async token =>
            {
                probeStarted.SetResult(true);
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            },
            cancellationSource.Token,
            lifecycleCallbacks: CreateLifecycleCallbacks(
                onOpened: (_, _, _) => openedCalls++,
                onHalfOpened: _ => halfOpenedCalls++));

        await probeStarted.Task;

        // Act
        await cancellationSource.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => probe);

        openedCalls.ShouldBe(2);

        halfOpenedCalls.ShouldBe(1);

        (await ExecuteStateAsync(
            state,
            _ => Task.FromResult(2),
            CancellationToken.None,
            lifecycleCallbacks: CreateLifecycleCallbacks(onHalfOpened: _ => halfOpenedCalls++))).ShouldBe(2);

        halfOpenedCalls.ShouldBe(2);
    }

    [Fact]
    public async Task ExecuteAsync_WhenProbeFails_ReopensAndAllowsRecoveryOnLaterProbe()
    {
        // Arrange
        var openedCalls = 0;
        var closedCalls = 0;
        var halfOpenCalls = 0;

        var state = CreateState(
            consecutiveThreshold: 1,
            breakDuration: TimeSpan.Zero);

        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (_, _, _) => openedCalls++)));

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(
                onOpened: (_, _, _) => openedCalls++,
                onHalfOpened: _ => halfOpenCalls++)));

        (await ExecuteStateAsync(
            state,
            _ => Task.FromResult(3),
            CancellationToken.None,
            lifecycleCallbacks: CreateLifecycleCallbacks(
                onClosed: _ => closedCalls++,
                onHalfOpened: _ => halfOpenCalls++))).ShouldBe(3);

        // Assert
        openedCalls.ShouldBe(2);
        halfOpenCalls.ShouldBe(2);
        closedCalls.ShouldBe(1);
    }

    [Fact]
    public async Task ExecuteAsync_WhenLifecycleCallbacksThrow_PreservesActionOutcomeAndCircuitState()
    {
        // Arrange
        var failuresReported = 0;

        var state = CreateState(consecutiveThreshold: 1, breakDuration: TimeSpan.Zero);

        // Act / Assert
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(
                onOpened: (_, _, _) => throw new ApplicationException("open callback"),
                onCallbackFailure: () => failuresReported++)));
        (await ExecuteStateAsync(
            state,
            _ => Task.FromResult(5),
            CancellationToken.None,
            lifecycleCallbacks: CreateLifecycleCallbacks(
                onClosed: _ => throw new ApplicationException("close callback"),
                onHalfOpened: _ => throw new ApplicationException("half-open callback"),
                onCallbackFailure: () => failuresReported++))).ShouldBe(5);
        (await ExecuteStateAsync(state, _ => Task.FromResult(6), CancellationToken.None)).ShouldBe(6);

        failuresReported.ShouldBe(3);
    }

    [Fact]
    public async Task ExecuteAsync_WhenLifecycleCallbackIsRunning_QueuesLaterTransitionsInOrder()
    {
        // Arrange
        var notifications = new List<string>();
        var openedCallbackStarted = NewCompletionSource<bool>();
        var releaseOpenedCallback = NewCompletionSource<bool>();

        var state = CreateState(
            consecutiveThreshold: 1,
            breakDuration: TimeSpan.Zero);
        var callbacks = CreateLifecycleCallbacks(
            onOpened: (_, _, _) =>
            {
                notifications.Add("opened-started");
                openedCallbackStarted.SetResult(true);
                releaseOpenedCallback.Task.GetAwaiter().GetResult();
                notifications.Add("opened-finished");
            },
            onClosed: _ => notifications.Add("closed"),
            onHalfOpened: _ => notifications.Add("half-opened"));

        var openingCall = Task.Run(() => ExecuteFailure(state, callbacks));
        await openedCallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        try
        {
            // Act
            (await ExecuteStateAsync(
                    state,
                    _ => Task.FromResult(11),
                    TestContext.Current.CancellationToken,
                    lifecycleCallbacks: callbacks)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBe(11);
        }
        finally
        {
            releaseOpenedCallback.SetResult(true);
        }

        await Should.ThrowAsync<InvalidOperationException>(() => openingCall);

        // Assert
        notifications.ShouldBe(OrderedLifecycleNotifications);
    }

    [Fact]
    public async Task ExecuteAsync_WhenNotificationsAreSaturated_OpensAndCancelsWaitingProbeWithoutLosingTransitions()
    {
        // Arrange
        var notifications = new List<string>();
        var callbackStarted = NewCompletionSource<bool>();
        var releaseCallback = NewCompletionSource<bool>();
        var saturated = NewCompletionSource<bool>();

        using var triggeringCancellation = new CancellationTokenSource();

        var opened = 0;

        var state = CreateState(consecutiveThreshold: 1, breakDuration: TimeSpan.Zero, notificationCapacity: 3);
        var callbacks = CreateLifecycleCallbacks(
            onOpened: (_, _, _) =>
            {
                notifications.Add("opened");
                if (Interlocked.Increment(ref opened) == 1)
                {
                    callbackStarted.TrySetResult(true);
                    releaseCallback.Task.GetAwaiter().GetResult();
                }
            },
            onHalfOpened: _ => notifications.Add("half-opened"),
            onClosed: _ => notifications.Add("closed"),
            onSaturated: () => saturated.TrySetResult(true));

        // Act & Assert

        // ReSharper disable once AccessToDisposedClosure
        // ReSharper disable once MethodSupportsCancellation
        var openingCall = Task.Run(() => ExecuteStateAsync(
            state,
            _ => Task.FromException<int>(new InvalidOperationException("handled failure")),
            triggeringCancellation.Token,
            lifecycleCallbacks: callbacks));

        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        try
        {
            (await ExecuteStateAsync(
                    state,
                    _ => Task.FromResult(1),
                    CancellationToken.None,
                    lifecycleCallbacks: callbacks)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBe(1);

            await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state, callbacks)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            using var cancellation = new CancellationTokenSource();

            var actionCalled = false;

            var waitingProbe = ExecuteStateAsync(
                state,
                _ =>
                {
                    actionCalled = true;
                    return Task.FromResult(2);
                },
                cancellation.Token,
                lifecycleCallbacks: callbacks);

            await saturated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            waitingProbe.IsCompleted.ShouldBeFalse();

            await cancellation.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(() => waitingProbe);

            actionCalled.ShouldBeFalse();

            await triggeringCancellation.CancelAsync();
        }
        finally
        {
            releaseCallback.TrySetResult(true);
        }

        await Should.ThrowAsync<InvalidOperationException>(() => openingCall);

        notifications.ShouldBe(OpenedHalfOpenedClosedOpenedNotifications);

        (await ExecuteStateAsync(state, _ => Task.FromResult(3), CancellationToken.None, lifecycleCallbacks: callbacks))
            .ShouldBe(3);

        notifications.ShouldBe(OpenedHalfOpenedClosedOpenedHalfOpenedClosedNotifications);
    }

    [Fact]
    public async Task ExecuteAsync_WhenLifecycleCallbackReentersState_RejectsReentry()
    {
        // Arrange
        // ReSharper disable once RedundantAssignment
        CircuitBreakerState? state = null;
        var callbackOrder = new List<string>();
        Exception? reentrantException = null;

        state = CreateState(consecutiveThreshold: 1, breakDuration: TimeSpan.Zero);

        var callbacks = CreateLifecycleCallbacks(
            onOpened: (_, _, _) =>
            {
                callbackOrder.Add("opened");
                try
                {
                    // ReSharper disable once AccessToModifiedClosure
                    ExecuteStateAsync(state, _ => Task.FromResult(12), CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception ex)
                {
                    reentrantException = ex;
                }
            },
            onClosed: _ => callbackOrder.Add("closed"),
            onHalfOpened: _ => callbackOrder.Add("half-opened"));

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state, callbacks));

        // Assert
        reentrantException.ShouldBeOfType<InvalidOperationException>();

        callbackOrder.ShouldBe(OpenedNotification);

        (await ExecuteStateAsync(
            state,
            _ => Task.FromResult(12),
            CancellationToken.None,
            lifecycleCallbacks: callbacks)).ShouldBe(12);

        callbackOrder.ShouldBe(OpenedHalfOpenedClosedNotifications);
    }

    [Fact]
    public async Task ExecuteAsync_WhenResultClassifierThrows_CountsOutcomeAsFailureAndReopensProbe()
    {
        // Arrange
        var classifierCalls = 0;
        var openedCalls = 0;

        var state = CreateState(consecutiveThreshold: 1, breakDuration: TimeSpan.Zero);

        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (_, _, _) => openedCalls++)));

        // Act
        await Should.ThrowAsync<ApplicationException>(() =>
            ExecuteStateAsync(
                state,
                _ => Task.FromResult(1),
                CancellationToken.None,
                isHandledResult: _ => Interlocked.Increment(ref classifierCalls) == 1
                    ? throw new ApplicationException("result classifier")
                    : false,
                lifecycleCallbacks: CreateLifecycleCallbacks(onOpened: (_, _, _) => openedCalls++)));

        // Assert
        openedCalls.ShouldBe(2);

        (await ExecuteStateAsync(state, _ => Task.FromResult(2), CancellationToken.None)).ShouldBe(2);
    }

    [Fact]
    public async Task ExecuteAsync_WhenExceptionClassifierThrows_PreservesOriginalActionExceptionAndCountsFailure()
    {
        // Arrange
        var actionException = new InvalidOperationException("original action failure");

        var state = CreateState(consecutiveThreshold: 1);

        // Act
        var thrown = await Should.ThrowAsync<InvalidOperationException>(() =>
            ExecuteStateAsync(
                state,
                _ => Task.FromException<int>(actionException),
                CancellationToken.None,
                isHandledException: (_, _) => throw new ApplicationException("exception classifier")));

        // Assert
        thrown.ShouldBeSameAs(actionException);

        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_WhenRatioSettingsAreOmitted_AllowsConsecutiveOnlyCircuit()
    {
        // Arrange
        var state = CreateState(consecutiveThreshold: 1);

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(state));

        // Assert
        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public void Constructor_WhenRatioSettingsAreMissingOrInvalid_Throws()
    {
        // Arrange & Act & Assert
        var missingMinimumThroughput = Should.Throw<ArgumentException>(() => CreateState(failureRatio: 0.5));
        missingMinimumThroughput.ParamName.ShouldBe("minimumThroughput");

        var missingSamplingDuration = Should.Throw<ArgumentException>(() => CreateState(
            failureRatio: 0.5,
            minimumThroughput: 2));
        missingSamplingDuration.ParamName.ShouldBe("samplingDuration");

        var invalidMinimumThroughput = Should.Throw<ArgumentOutOfRangeException>(() => CreateState(
            failureRatio: 0.5,
            minimumThroughput: 1,
            samplingDuration: TimeSpan.FromSeconds(30)));
        invalidMinimumThroughput.ParamName.ShouldBe("minimumThroughput.Value");

        var invalidSamplingDuration = Should.Throw<ArgumentOutOfRangeException>(() => CreateState(
            failureRatio: 0.5,
            minimumThroughput: 2,
            samplingDuration: TimeSpan.Zero));
        invalidSamplingDuration.ParamName.ShouldBe("samplingDuration");
    }

    [Fact]
    public async Task ExecuteAsync_WhenRatioMinimumThroughputIsTwo_OpensAfterTwoSamples()
    {
        // Arrange
        string? openReason = null;

        var state = CreateState(
            failureRatio: 1,
            minimumThroughput: 2,
            samplingDuration: TimeSpan.FromSeconds(30));

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (reason, _, _) => openReason = reason)));

        // Assert
        openReason.ShouldBeNull();

        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (reason, _, _) => openReason = reason)));

        openReason.ShouldBe("ratio");

        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_WhenRatioThresholdIsReached_OpensOnlyAfterMinimumThroughput()
    {
        // Arrange
        string? openReason = null;

        var state = CreateState(
            failureRatio: 0.5,
            minimumThroughput: 4,
            samplingDuration: TimeSpan.FromSeconds(30));

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (reason, _, _) => openReason = reason)));

        (await ExecuteStateAsync(state, _ => Task.FromResult(1), CancellationToken.None)).ShouldBe(1);
        (await ExecuteStateAsync(state, _ => Task.FromResult(2), CancellationToken.None)).ShouldBe(2);

        // Assert
        openReason.ShouldBeNull();

        await Should.ThrowAsync<InvalidOperationException>(() => ExecuteFailure(
            state,
            CreateLifecycleCallbacks(onOpened: (reason, _, _) => openReason = reason)));

        openReason.ShouldBe("ratio");

        await Should.ThrowAsync<BrokenCircuitException>(() =>
            ExecuteStateAsync(state, _ => Task.FromResult(3), CancellationToken.None));
    }

    [Fact]
    public async Task GetOrAdd_WhenCalledConcurrently_CreatesOneSharedStateAndIsolatesKeysAndRegistries()
    {
        // Arrange
        var registry = new ResiliencePipelineRegistry<string>();
        var createCalls = 0;
        var readyCalls = 0;
        var allReady = NewCompletionSource<bool>();
        var release = NewCompletionSource<bool>();

        // Act
        var pendingStates = Enumerable.Range(0, 24).Select(_ => Task.Run(async () =>
        {
            if (Interlocked.Increment(ref readyCalls) == 24)
            {
                allReady.SetResult(true);
            }

            await release.Task;

            return CircuitBreakerState.GetOrAdd(
                registry,
                "shared",
                () =>
                {
                    Interlocked.Increment(ref createCalls);
                    return CreateState();
                });
        })).ToArray();

        await allReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        release.SetResult(true);

        var states = await Task.WhenAll(pendingStates);

        // Assert
        createCalls.ShouldBe(1);

        states.All(state => ReferenceEquals(state, states[0])).ShouldBeTrue();

        CircuitBreakerState.GetOrAdd(registry, "different-key", () => CreateState()).ShouldNotBeSameAs(states[0]);

        CircuitBreakerState.GetOrAdd(new ResiliencePipelineRegistry<string>(), "shared", () => CreateState())
            .ShouldNotBeSameAs(states[0]);
    }

    private static Task<int> ExecuteFailure(
        CircuitBreakerState state,
        CircuitBreakerLifecycleCallbacks? lifecycleCallbacks = null)
    {
        return ExecuteStateAsync(
            state,
            _ => Task.FromException<int>(new InvalidOperationException("handled failure")),
            CancellationToken.None,
            lifecycleCallbacks: lifecycleCallbacks);
    }

    private static async Task<TResult> ExecuteStateAsync<TResult>(
        CircuitBreakerState state,
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken token,
        Func<Exception, CancellationToken, bool>? isHandledException = null,
        Func<TResult, bool>? isHandledResult = null,
        CircuitBreakerLifecycleCallbacks? lifecycleCallbacks = null)
    {
        var outcome = await state.ExecuteAsync(
            action,
            isHandledException ?? ((_, _) => true),
            isHandledResult ?? (_ => false),
            lifecycleCallbacks ?? CircuitBreakerLifecycleCallbacks.Empty,
            token);

        return outcome.GetResultOrThrow();
    }

    private static TaskCompletionSource<T> NewCompletionSource<T>()
    {
        return new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static CircuitBreakerState CreateState(
        int? consecutiveThreshold = null,
        double? failureRatio = null,
        int? minimumThroughput = null,
        TimeSpan? samplingDuration = null,
        TimeSpan? breakDuration = null,
        int notificationCapacity = BoundedLifecycleNotificationDispatcher.DefaultCapacity)
    {
        return new CircuitBreakerState(
            new CircuitBreakerConfiguration(
                consecutiveThreshold,
                failureRatio,
                minimumThroughput,
                samplingDuration,
                breakDuration ?? TimeSpan.FromHours(1)),
            notificationCapacity: notificationCapacity);
    }

    private static CircuitBreakerLifecycleCallbacks CreateLifecycleCallbacks(
        Action<string, Exception?, TimeSpan>? onOpened = null,
        Action<string>? onClosed = null,
        Action<string>? onHalfOpened = null,
        Action? onCallbackFailure = null,
        Action? onSaturated = null)
    {
        return new CircuitBreakerLifecycleCallbacks(
            onOpened,
            onClosed,
            onHalfOpened,
            onCallbackFailure,
            onSaturated);
    }
}
