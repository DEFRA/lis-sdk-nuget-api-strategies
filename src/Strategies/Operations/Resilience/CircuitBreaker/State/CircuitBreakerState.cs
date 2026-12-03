// <copyright file="CircuitBreakerState.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Strategies.Operations.Resilience.CircuitBreaker.State;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Polly.CircuitBreaker;
using Polly.Registry;

internal sealed class CircuitBreakerState
{
    // Keep circuits isolated by registry instance and key, while allowing short-lived strategies to share the same state.
    private static readonly ConditionalWeakTable<ResiliencePipelineRegistry<string>,
        ConcurrentDictionary<string, Lazy<CircuitBreakerState>>> States = new();

    private static readonly AsyncLocal<CallbackFrame?> ActiveCallback = new();

    // All status, generation, and counter changes are serialized here; user actions and lifecycle callbacks run outside
    // this lock.
    private readonly Lock gate = new();
    private readonly BoundedLifecycleNotificationDispatcher dispatcher;
    private readonly int? consecutiveThreshold;
    private readonly double? failureRatio;
    private readonly int? minimumThroughput;
    private readonly BoundedRatioSampler? ratioSampler;
    private readonly TimeSpan? samplingDuration;
    private readonly TimeSpan breakDuration;
    private CircuitStatus status;
    private int consecutiveFailures;
    private long openedAt;
    private long generation;
    private string? openReason;
    private BoundedLifecycleNotificationDispatcher.Reservation? closedOpeningReservation;
    private TaskCompletionSource<bool> stateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int configurationConflictReported;

    public CircuitBreakerState(
        CircuitBreakerConfiguration configuration,
        Func<long>? timestampProvider = null,
        long? timestampFrequency = null,
        int notificationCapacity = BoundedLifecycleNotificationDispatcher.DefaultCapacity)
    {
        ValidateConfiguration(
            configuration.MinimumThroughput,
            configuration.SamplingDuration,
            configuration.FailureRatio);

        consecutiveThreshold = configuration.ConsecutiveThreshold;
        failureRatio = configuration.FailureRatio;
        minimumThroughput = configuration.MinimumThroughput;
        samplingDuration = configuration.SamplingDuration;
        ratioSampler = configuration.FailureRatio.HasValue
            ? new BoundedRatioSampler(configuration.SamplingDuration!.Value, timestampProvider, timestampFrequency)
            : null;
        breakDuration = configuration.BreakDuration;

        dispatcher = new BoundedLifecycleNotificationDispatcher(InvokeNotification, notificationCapacity);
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
        // Lazy initialization ensures concurrent callers use the configuration of the single state stored for this
        // registry/key.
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
        CircuitBreakerLifecycleCallbacks lifecycleCallbacks,
        CancellationToken token)
    {
        // Reject direct callback re-entry before it can wait on notification capacity held by that callback.
        for (var frame = ActiveCallback.Value; frame != null; frame = frame.Parent)
        {
            if (ReferenceEquals(frame.State, this))
            {
                throw new InvalidOperationException("A lifecycle callback cannot execute its own circuit.");
            }
        }

        token.ThrowIfCancellationRequested();

        var admission = await AdmitAsync<TResult>(lifecycleCallbacks, token).ConfigureAwait(false);

        if (admission.Rejection != null)
        {
            return admission.Rejection.Value;
        }

        using var reservation = admission.Reservation;

        if (admission.Dispatch)
        {
            dispatcher.Dispatch();
        }

        return await ExecuteActionAsync(
            action,
            isHandledException,
            isHandledResult,
            lifecycleCallbacks,
            admission,
            token).ConfigureAwait(false);
    }

    private static void ValidateConfiguration(
        int? minimumThroughput,
        TimeSpan? samplingDuration,
        double? failureRatio)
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
    }

    private async Task<Admission<TResult>> AdmitAsync<TResult>(
        CircuitBreakerLifecycleCallbacks lifecycleCallbacks,
        CancellationToken token)
    {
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
                        // The caller that changed Open to HalfOpen owns the sole probe; all other callers are rejected.
                        return new Admission<TResult>(
                            0,
                            null,
                            null,
                            false,
                            CircuitBreakerExecutionOutcome<TResult>.FromException(
                                new BrokenCircuitException("The circuit is half-open.", TimeSpan.Zero),
                                false,
                                isCircuitRejection: true));
                    case CircuitStatus.Open:
                        {
                            var elapsed = Stopwatch.GetElapsedTime(openedAt);

                            if (elapsed < breakDuration)
                            {
                                return new Admission<TResult>(
                                    0,
                                    null,
                                    null,
                                    false,
                                    CircuitBreakerExecutionOutcome<TResult>.FromException(
                                        new BrokenCircuitException("The circuit is open.", breakDuration - elapsed),
                                        false,
                                        isCircuitRejection: true));
                            }

                            break;
                        }
                }

                stateChangeSignal = stateChanged.Task;
            }

            // A probe reserves its half-open notification, its outcome notification, and a slot to carry forward if it closes.
            reservation = await dispatcher.ReserveAsync(
                3,
                stateChangeSignal,
                token,
                lifecycleCallbacks.OnSaturated).ConfigureAwait(false);

            if (reservation == null)
            {
                continue;
            }

            lock (gate)
            {
                // Capacity waits happen outside the state lock, so recheck the state before committing probe admission.
                if (!token.IsCancellationRequested && status == CircuitStatus.Open &&
                    Stopwatch.GetElapsedTime(openedAt) >= breakDuration)
                {
                    status = CircuitStatus.HalfOpen;
                    generation++;

                    NotifyStateChanged();

                    probeReason = openReason!;
                    var reason = probeReason;

                    dispatch = dispatcher.Enqueue(
                        () => lifecycleCallbacks.OnHalfOpened?.Invoke(reason),
                        reservation,
                        false,
                        lifecycleCallbacks.OnCallbackFailure);

                    currentGeneration = generation;

                    break;
                }
            }

            reservation.Dispose();

            token.ThrowIfCancellationRequested();
        }

        return new Admission<TResult>(currentGeneration, probeReason, reservation, dispatch, null);
    }

    private async Task<CircuitBreakerExecutionOutcome<TResult>> ExecuteActionAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        Func<Exception, CancellationToken, bool> isHandledException,
        Func<TResult, bool> isHandledResult,
        CircuitBreakerLifecycleCallbacks lifecycleCallbacks,
        Admission<TResult> admission,
        CancellationToken token)
    {
        TResult result;

        try
        {
            result = await action(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && token.IsCancellationRequested)
            {
                if (admission.ProbeReason != null)
                {
                    Complete(
                        admission.CurrentGeneration,
                        admission.ProbeReason,
                        true,
                        ex,
                        admission.Reservation,
                        lifecycleCallbacks);
                }
                else
                {
                    Complete(
                        admission.CurrentGeneration,
                        admission.ProbeReason,
                        false,
                        null,
                        admission.Reservation,
                        lifecycleCallbacks);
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
                Complete(
                    admission.CurrentGeneration,
                    admission.ProbeReason,
                    true,
                    ex,
                    admission.Reservation,
                    lifecycleCallbacks);

                return CircuitBreakerExecutionOutcome<TResult>.FromException(ex, false);
            }

            Complete(
                admission.CurrentGeneration,
                admission.ProbeReason,
                handled,
                ex,
                admission.Reservation,
                lifecycleCallbacks);

            return CircuitBreakerExecutionOutcome<TResult>.FromException(ex, handled);
        }

        bool handledResult;

        try
        {
            handledResult = isHandledResult(result);
        }
        catch (Exception classifierException)
        {
            Complete(
                admission.CurrentGeneration,
                admission.ProbeReason,
                true,
                classifierException,
                admission.Reservation,
                lifecycleCallbacks);

            return CircuitBreakerExecutionOutcome<TResult>.FromException(classifierException, false);
        }

        Complete(
            admission.CurrentGeneration,
            admission.ProbeReason,
            handledResult,
            null,
            admission.Reservation,
            lifecycleCallbacks);

        return CircuitBreakerExecutionOutcome<TResult>.FromResult(result);
    }

    private void Complete(
        long currentGeneration,
        string? probeReason,
        bool handled,
        Exception? exception,
        BoundedLifecycleNotificationDispatcher.Reservation? reservation,
        CircuitBreakerLifecycleCallbacks lifecycleCallbacks)
    {
        // Carry this execution's handlers through completion so shared state does not retain strategy-owned callbacks.
        var dispatch = false;

        lock (gate)
        {
            // Requests admitted in an older generation may finish, but cannot alter the newer circuit state.
            if (generation != currentGeneration)
            {
                return;
            }

            dispatch = probeReason != null
                ? CompleteProbe(probeReason, handled, exception, reservation, lifecycleCallbacks)
                : CompleteClosedOutcome(handled, exception, dispatch, lifecycleCallbacks);
        }

        reservation?.Dispose();

        if (dispatch)
        {
            dispatcher.Dispatch();
        }
    }

    private bool CompleteClosedOutcome(
        bool handled,
        Exception? exception,
        bool dispatch,
        CircuitBreakerLifecycleCallbacks lifecycleCallbacks)
    {
        // Consecutive count increments only for handled outcomes; ratio sampling records every classified outcome.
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
            // Check consecutive first so it supplies the reason if both thresholds are reached by this outcome.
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
                () => lifecycleCallbacks.OnOpened?.Invoke(opened, exception, breakDuration),
                openingReservation,
                true,
                lifecycleCallbacks.OnCallbackFailure);

            openingReservation?.Dispose();
        }

        return dispatch;
    }

    private bool CompleteProbe(
        string probeReason,
        bool handled,
        Exception? exception,
        BoundedLifecycleNotificationDispatcher.Reservation? reservation,
        CircuitBreakerLifecycleCallbacks lifecycleCallbacks)
    {
        bool dispatch;
        if (handled)
        {
            Open(probeReason);

            dispatch = dispatcher.Enqueue(
                () => lifecycleCallbacks.OnOpened?.Invoke(probeReason, exception, breakDuration),
                reservation,
                true,
                lifecycleCallbacks.OnCallbackFailure);
        }
        else
        {
            status = CircuitStatus.Closed;
            generation++;

            NotifyStateChanged();

            ClearSamples();

            dispatch = dispatcher.Enqueue(
                () => lifecycleCallbacks.OnClosed?.Invoke(probeReason),
                reservation,
                false,
                lifecycleCallbacks.OnCallbackFailure);

            closedOpeningReservation = reservation!.TransferSlot();
        }

        return dispatch;
    }

    private void InvokeNotification(Action notification, Action? onCallbackFailure)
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
        // Starting a new open generation invalidates in-flight completions and resets both closed-state counters.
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

    private readonly record struct Admission<TResult>(
        long CurrentGeneration,
        string? ProbeReason,
        BoundedLifecycleNotificationDispatcher.Reservation? Reservation,
        bool Dispatch,
        CircuitBreakerExecutionOutcome<TResult>? Rejection);

    private sealed record CallbackFrame(CircuitBreakerState State, CallbackFrame? Parent);
}
