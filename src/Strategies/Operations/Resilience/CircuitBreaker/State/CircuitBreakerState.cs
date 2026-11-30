// <copyright file="CircuitBreakerState.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Polly.CircuitBreaker;
using Polly.Registry;

internal sealed class CircuitBreakerState
{
    private static readonly ConditionalWeakTable<ResiliencePipelineRegistry<string>,
        ConcurrentDictionary<string, Lazy<CircuitBreakerState>>> States = new();

    private static readonly AsyncLocal<CallbackFrame?> ActiveCallback = new();

    private readonly Lock gate = new();
    private readonly BoundedLifecycleNotificationDispatcher dispatcher;
    private readonly Action? onCallbackFailure;
    private readonly int? consecutiveThreshold;
    private readonly double? failureRatio;
    private readonly int? minimumThroughput;
    private readonly BoundedRatioSampler? ratioSampler;
    private readonly TimeSpan? samplingDuration;
    private readonly TimeSpan breakDuration;
    private readonly Action<string, Exception?, TimeSpan> onOpened;
    private readonly Action<string> onClosed;
    private readonly Action<string> onHalfOpened;
    private CircuitStatus status;
    private int consecutiveFailures;
    private long openedAt;
    private long generation;
    private string? openReason;
    private BoundedLifecycleNotificationDispatcher.Reservation? closedOpeningReservation;
    private TaskCompletionSource<bool> stateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int configurationConflictReported;

    public CircuitBreakerState(
        int? consecutiveThreshold,
        double? failureRatio,
        int? minimumThroughput,
        TimeSpan? samplingDuration,
        TimeSpan breakDuration,
        Action<string, Exception?, TimeSpan> onOpened,
        Action<string> onClosed,
        Action<string> onHalfOpened,
        Func<long>? timestampProvider = null,
        long? timestampFrequency = null,
        Action? onCallbackFailure = null,
        Action? onSaturated = null,
        int notificationCapacity = BoundedLifecycleNotificationDispatcher.DefaultCapacity)
    {
        if (minimumThroughput.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(minimumThroughput.Value, 2);
        }

        if (samplingDuration.HasValue && samplingDuration.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(samplingDuration));
        }

        if (failureRatio.HasValue && !minimumThroughput.HasValue)
        {
            throw new ArgumentException(
                "Minimum throughput is required when failure ratio is configured.",
                nameof(minimumThroughput));
        }

        if (failureRatio.HasValue && !samplingDuration.HasValue)
        {
            throw new ArgumentException(
                "Sampling duration is required when failure ratio is configured.",
                nameof(samplingDuration));
        }

        this.consecutiveThreshold = consecutiveThreshold;
        this.failureRatio = failureRatio;
        this.minimumThroughput = minimumThroughput;
        this.samplingDuration = samplingDuration;
        ratioSampler = failureRatio.HasValue
            ? new BoundedRatioSampler(samplingDuration!.Value, timestampProvider, timestampFrequency)
            : null;
        this.breakDuration = breakDuration;
        this.onOpened = onOpened;
        this.onClosed = onClosed;
        this.onHalfOpened = onHalfOpened;
        this.onCallbackFailure = onCallbackFailure;

        dispatcher = new BoundedLifecycleNotificationDispatcher(InvokeNotification, onSaturated, notificationCapacity);
    }

    private enum CircuitStatus
    {
        Closed,
        Open,
        HalfOpen,
    }

    public static CircuitBreakerState GetOrAdd(
        ResiliencePipelineRegistry<string> registry,
        string key,
        Func<CircuitBreakerState> create)
    {
        var states = States.GetValue(
            registry,
            _ => new ConcurrentDictionary<string, Lazy<CircuitBreakerState>>());

        return states.GetOrAdd(key, _ => new Lazy<CircuitBreakerState>(create)).Value;
    }

    public bool TryReportConfigurationConflict(
        int? requestedConsecutiveThreshold,
        double? requestedFailureRatio,
        int? requestedMinimumThroughput,
        TimeSpan? requestedSamplingDuration,
        TimeSpan requestedBreakDuration)
    {
        var different = consecutiveThreshold != requestedConsecutiveThreshold ||
                        !Nullable.Equals(failureRatio, requestedFailureRatio) ||
                        minimumThroughput != requestedMinimumThroughput ||
                        samplingDuration != requestedSamplingDuration ||
                        breakDuration != requestedBreakDuration;

        return different && Interlocked.Exchange(ref configurationConflictReported, 1) == 0;
    }

    public async Task<CircuitBreakerExecutionOutcome<TResult>> ExecuteAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        Func<Exception, CancellationToken, bool> isHandledException,
        Func<TResult, bool> isHandledResult,
        CancellationToken token)
    {
        for (var frame = ActiveCallback.Value; frame != null; frame = frame.Parent)
        {
            if (ReferenceEquals(frame.State, this))
            {
                throw new InvalidOperationException("A lifecycle callback cannot execute its own circuit.");
            }
        }

        token.ThrowIfCancellationRequested();

        long currentGeneration;
        string? probeReason;
        BoundedLifecycleNotificationDispatcher.Reservation? reservation;
        bool dispatch;

        while (true)
        {
            token.ThrowIfCancellationRequested();

            Task stateChangeSignal;

            lock (gate)
            {
                if (status == CircuitStatus.Closed)
                {
                    currentGeneration = generation;
                    probeReason = null;
                    reservation = null;
                    dispatch = false;
                    break;
                }

                // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault
                switch (status)
                {
                    case CircuitStatus.HalfOpen:
                        return CircuitBreakerExecutionOutcome<TResult>.FromException(
                            new BrokenCircuitException("The circuit is half-open.", TimeSpan.Zero),
                            false,
                            isCircuitRejection: true);
                    case CircuitStatus.Open:
                    {
                        var elapsed = Stopwatch.GetElapsedTime(openedAt);
                        if (elapsed < breakDuration)
                        {
                            return CircuitBreakerExecutionOutcome<TResult>.FromException(
                                new BrokenCircuitException("The circuit is open.", breakDuration - elapsed),
                                false,
                                isCircuitRejection: true);
                        }

                        break;
                    }
                }

                stateChangeSignal = stateChanged.Task;
            }

            reservation = await dispatcher.ReserveAsync(3, stateChangeSignal, token).ConfigureAwait(false);

            if (reservation == null)
            {
                continue;
            }

            lock (gate)
            {
                if (!token.IsCancellationRequested && status == CircuitStatus.Open &&
                    Stopwatch.GetElapsedTime(openedAt) >= breakDuration)
                {
                    status = CircuitStatus.HalfOpen;
                    generation++;
                    NotifyStateChanged();
                    probeReason = openReason!;
                    var reason = probeReason;

                    dispatch = dispatcher.Enqueue(() => onHalfOpened(reason), reservation, false);

                    currentGeneration = generation;

                    break;
                }
            }

            reservation.Dispose();

            token.ThrowIfCancellationRequested();
        }

        using var admission = reservation;

        if (dispatch)
        {
            dispatcher.Dispatch();
        }

        TResult result;

        try
        {
            result = await action(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && token.IsCancellationRequested)
            {
                if (probeReason != null)
                {
                    Complete(currentGeneration, probeReason, true, ex, reservation);
                }
                else
                {
                    Complete(currentGeneration, probeReason, false, null, reservation);
                }

                return CircuitBreakerExecutionOutcome<TResult>.FromException(ex, false);
            }

            bool handled;

            try
            {
                handled = isHandledException(ex, token);
            }
            catch
            {
                Complete(currentGeneration, probeReason, true, ex, reservation);

                return CircuitBreakerExecutionOutcome<TResult>.FromException(ex, false);
            }

            Complete(currentGeneration, probeReason, handled, ex, reservation);

            return CircuitBreakerExecutionOutcome<TResult>.FromException(ex, handled);
        }

        bool handledResult;

        try
        {
            handledResult = isHandledResult(result);
        }
        catch (Exception classifierException)
        {
            Complete(currentGeneration, probeReason, true, classifierException, reservation);

            return CircuitBreakerExecutionOutcome<TResult>.FromException(classifierException, false);
        }

        Complete(currentGeneration, probeReason, handledResult, null, reservation);

        return CircuitBreakerExecutionOutcome<TResult>.FromResult(result);
    }

    private void Complete(
        long currentGeneration,
        string? probeReason,
        bool handled,
        Exception? exception,
        BoundedLifecycleNotificationDispatcher.Reservation? reservation)
    {
        var dispatch = false;

        lock (gate)
        {
            if (generation != currentGeneration)
            {
                return;
            }

            if (probeReason != null)
            {
                if (handled)
                {
                    Open(probeReason);

                    dispatch = dispatcher.Enqueue(
                        () => onOpened(probeReason, exception, breakDuration), reservation, true);
                }
                else
                {
                    status = CircuitStatus.Closed;
                    generation++;

                    NotifyStateChanged();
                    ClearSamples();

                    dispatch = dispatcher.Enqueue(() => onClosed(probeReason), reservation, false);

                    closedOpeningReservation = reservation!.TransferSlot();
                }
            }
            else
            {
                if (consecutiveThreshold.HasValue)
                {
                    consecutiveFailures = handled ? consecutiveFailures + 1 : 0;
                }

                if (failureRatio.HasValue)
                {
                    ratioSampler!.Add(handled);
                }

                var opened = handled switch
                {
                    true when consecutiveThreshold.HasValue && consecutiveFailures >= consecutiveThreshold.Value =>
                        "consecutive",
                    true when failureRatio.HasValue && ratioSampler!.SampleCount >= minimumThroughput!.Value &&
                              (double)ratioSampler.FailureCount / ratioSampler.SampleCount >= failureRatio.Value =>
                        "ratio",
                    _ => null,
                };

                if (opened != null)
                {
                    Open(opened);

                    var openingReservation = closedOpeningReservation;
                    closedOpeningReservation = null;

                    dispatch = dispatcher.Enqueue(
                        () => onOpened(opened, exception, breakDuration), openingReservation, true);

                    openingReservation?.Dispose();
                }
            }
        }

        reservation?.Dispose();

        if (dispatch)
        {
            dispatcher.Dispatch();
        }
    }

    private void InvokeNotification(Action notification)
    {
        var previous = ActiveCallback.Value;

        ActiveCallback.Value = new CallbackFrame(this, previous);

        try
        {
            notification();
        }
        catch
        {
            try
            {
                onCallbackFailure?.Invoke();
            }
            catch
            {
                // Diagnostic failures must not change the protected operation.
            }
        }
        finally
        {
            ActiveCallback.Value = previous;
        }
    }

    private void Open(string reason)
    {
        status = CircuitStatus.Open;
        openReason = reason;
        openedAt = Stopwatch.GetTimestamp();
        generation++;

        NotifyStateChanged();
        ClearSamples();
    }

    private void ClearSamples()
    {
        consecutiveFailures = 0;

        ratioSampler?.Clear();
    }

    private void NotifyStateChanged()
    {
        var previous = stateChanged;
        stateChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        previous.TrySetResult(true);
    }

    private sealed record CallbackFrame(CircuitBreakerState State, CallbackFrame? Parent);
}
