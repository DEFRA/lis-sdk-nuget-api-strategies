// <copyright file="CircuitBreakerStrategy.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Exceptions;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Exceptions.Base;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Operations.Resilience.CircuitBreaker;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Operations.Resilience.CircuitBreaker.Policies;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Base;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Constants;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.Constants;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;
using Polly.Registry;

/// <summary>
/// Circuit Breaker strategy builder.
/// </summary>
/// <typeparam name="TService">The type of the service class that is consuming the builder.</typeparam>
public sealed partial class CircuitBreakerStrategy<TService>
    : StrategyBase<TService, ICircuitBreakerStrategy<TService>>,
        ICircuitBreakerStrategy<TService>
    where TService : class
{
    private const int DefaultDurationOfBreakMs = 30_000;

    public CircuitBreakerStrategy(ResiliencePipelineRegistry<string> pipelineRegistry)
    {
        PipelineRegistry = pipelineRegistry;

        SetParentBuilder(this);
    }

    private ResiliencePipelineRegistry<string> PipelineRegistry { get; set; }

    private List<Func<Exception, CancellationToken, bool>> HandledExceptions { get; } = [];

    private List<Func<Exception, CancellationToken, bool>> ExcludedExceptions { get; } =
    [
        (ex, _) => ex is StrategyPreConditionException,
        (ex, _) => ex is ArgumentException,
        (ex, _) => ex is ArgumentNullException,
        (ex, _) => ex is ArgumentOutOfRangeException,
        (ex, _) => ex is InvalidOperationException,
        (ex, _) => ex is UnauthorizedAccessException,
    ];

    private List<Delegate> HandledResultPredicates { get; } = [];

    private Delegate? ConfiguredAction { get; set; }

    private Delegate? ConfiguredFallback { get; set; }

    private string? CircuitKey { get; set; }

    private int? ConsecutiveFailureThreshold { get; set; }

    private double? FailureRatio { get; set; }

    private int? SamplingDurationMs { get; set; }

    private int? MinimumThroughput { get; set; }

    private int DurationOfBreakMs { get; set; } = DefaultDurationOfBreakMs;

    private Action<Exception, TimeSpan>? OnBreakAction { get; set; }

    private Action? OnResetAction { get; set; }

    private Action? OnHalfOpenAction { get; set; }

    public ICircuitBreakerStrategy<TService> WithCircuitKey(string circuitKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(circuitKey);

        CircuitKey = circuitKey;
        TargetDescription = $"circuit-breaker-{circuitKey}";

        if (ActionDescription == null)
        {
            WithActionDescription("Circuit Breaker Scoped Action");
        }

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithPolicy(ICircuitBreakerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        policy.Execute(this);

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithAction(Func<CancellationToken, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        ConfiguredAction = new Func<CancellationToken, Task<object?>>(async ct =>
        {
            await action(ct);
            return null;
        });

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithAction<TResult>(Func<CancellationToken, Task<TResult>> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        ConfiguredAction = action;

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithConsecutiveFailureThreshold(int consecutiveFailureThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(consecutiveFailureThreshold, 1);

        ConsecutiveFailureThreshold = consecutiveFailureThreshold;

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithFailureRatio(double failureRatio)
    {
        if (!double.IsFinite(failureRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(failureRatio));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(failureRatio, 0.001);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(failureRatio, 1.0);

        FailureRatio = failureRatio;

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithSamplingDuration(int samplingDurationMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(samplingDurationMs, 1);

        SamplingDurationMs = samplingDurationMs;

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithMinimumThroughput(int minimumThroughput)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumThroughput, 2);

        MinimumThroughput = minimumThroughput;

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithDurationOfBreak(int durationOfBreakMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(durationOfBreakMs, 1);

        DurationOfBreakMs = durationOfBreakMs;

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithHandledException<TException>()
        where TException : Exception
    {
        HandledExceptions.Add((ex, _) => ex is TException);

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithHandledException(Func<Exception, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        HandledExceptions.Add((ex, _) => predicate(ex));

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithHandledException(Func<Exception, CancellationToken, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        HandledExceptions.Add(predicate);

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithExcludedException<TException>()
        where TException : Exception
    {
        ExcludedExceptions.Add((ex, _) => ex is TException);

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithExcludedException(Func<Exception, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        ExcludedExceptions.Add((ex, _) => predicate(ex));

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithExcludedException(Func<Exception, CancellationToken, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        ExcludedExceptions.Add(predicate);

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithHandledResult<TResult>(Func<TResult, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        HandledResultPredicates.Add(predicate);

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithFallback(Func<CancellationToken, Task> fallbackAction)
    {
        ArgumentNullException.ThrowIfNull(fallbackAction);

        ConfiguredFallback = new Func<CancellationToken, Task<object?>>(async ct =>
        {
            await fallbackAction(ct);
            return null;
        });

        return this;
    }

    public ICircuitBreakerStrategy<TService> WithFallback<TResult>(
        Func<CancellationToken, Task<TResult>> fallbackAction)
    {
        ArgumentNullException.ThrowIfNull(fallbackAction);

        ConfiguredFallback = fallbackAction;

        return this;
    }

    public ICircuitBreakerStrategy<TService> OnBreak(Action<Exception, TimeSpan> onBreakAction)
    {
        ArgumentNullException.ThrowIfNull(onBreakAction);

        OnBreakAction = onBreakAction;

        return this;
    }

    public ICircuitBreakerStrategy<TService> OnReset(Action onResetAction)
    {
        ArgumentNullException.ThrowIfNull(onResetAction);

        OnResetAction = onResetAction;

        return this;
    }

    public ICircuitBreakerStrategy<TService> OnHalfOpen(Action onHalfOpenAction)
    {
        ArgumentNullException.ThrowIfNull(onHalfOpenAction);

        OnHalfOpenAction = onHalfOpenAction;

        return this;
    }

    public async Task Execute()
    {
        await Execute<object?>();
    }

    public async Task<TResult> Execute<TResult>()
    {
        ValidateConfiguration();

        EnsureOperatorHasRequiredPermissions();

        LogExecutingAction();

        await InvokeBeforeExecuteAction();

        await ExecuteRequestValidation();

        var circuit = GetOrCreateCircuit(CircuitKey!);
        var ct = CancellationToken!.Value;
        var lifecycleCallbacks = CreateLifecycleCallbacks(CircuitKey!);

        var handledExceptionPredicates = HandledExceptions.ToArray();
        var excludedExceptionPredicates = ExcludedExceptions.ToArray();
        var handledResultPredicates = HandledResultPredicates.OfType<Func<TResult, bool>>().ToArray();

        // ReSharper disable once MoveLocalFunctionAfterJumpStatement
        static bool IsHandledException(
            Exception exception,
            CancellationToken token,
            IReadOnlyList<Func<Exception, CancellationToken, bool>> handledPredicates,
            IReadOnlyList<Func<Exception, CancellationToken, bool>> excludedPredicates)
        {
            if (exception is OperationCanceledException && token.IsCancellationRequested)
            {
                return false;
            }

            if (excludedPredicates.Any(predicate => predicate(exception, token)))
            {
                return false;
            }

            return handledPredicates.Count == 0 ||
                   handledPredicates.Any(predicate => predicate(exception, token));
        }

        var outcome = await circuit.ExecuteAsync(
            ExecuteConfiguredActionAsync<TResult>,
            (exception, token) => IsHandledException(
                exception,
                token,
                handledExceptionPredicates,
                excludedExceptionPredicates),
            result => handledResultPredicates.Any(predicate => predicate(result)),
            lifecycleCallbacks,
            ct);

        if (outcome.IsCircuitRejection)
        {
            var exception = outcome.Exception!;

            LogCircuitBreakerOpen(CircuitKey!, exception);

            if (ConfiguredFallback != null)
            {
                return await ExecuteFallbackWithLoggingAsync<TResult>(ct);
            }

            throw new CircuitBreakerOpenException(
                $"Circuit breaker '{CircuitKey!}' is open. Requests are temporarily blocked.",
                exception);
        }

        if (outcome.Exception is { } actionException)
        {
            if (outcome.IsHandledException)
            {
                LogCircuitBreakerOperationEncounteredHandledFailure(CircuitKey!, actionException);

                if (ConfiguredFallback != null)
                {
                    return await ExecuteFallbackWithLoggingAsync<TResult>(ct);
                }
            }

            outcome.GetResultOrThrow();
        }

        var result = outcome.GetResultOrThrow();

        await InvokeAfterExecuteAction();

        LogSuccessfullyExecutedAction();

        return result;
    }

    private void ValidateConfiguration()
    {
        if (Logger == null)
        {
            throw new InvalidOperationException(StrategyConstants.Errors.LoggerRequired);
        }

        if (CancellationToken == null)
        {
            throw new InvalidOperationException(StrategyConstants.Errors.CancellationTokenRequired);
        }

        if (CircuitKey == null)
        {
            throw new InvalidOperationException(CircuitBreakerStrategyConstants.Errors.CircuitKeyRequired);
        }

        if (ActionDescription == null)
        {
            throw new InvalidOperationException(StrategyConstants.Errors.ActionDescriptionRequired);
        }

        if (TargetDescription == null)
        {
            throw new InvalidOperationException(StrategyConstants.Errors.TargetDescriptionRequired);
        }

        if (ConfiguredAction is null)
        {
            throw new InvalidOperationException(CircuitBreakerStrategyConstants.Errors.ActionRequired);
        }

        if (ConsecutiveFailureThreshold == null && FailureRatio == null)
        {
            throw new InvalidOperationException(CircuitBreakerStrategyConstants.Errors.ThresholdsRequired);
        }

        if (FailureRatio.HasValue)
        {
            if (MinimumThroughput == null)
            {
                throw new InvalidOperationException(
                    CircuitBreakerStrategyConstants.Errors.MinimumThroughputRequired);
            }

            if (SamplingDurationMs == null)
            {
                throw new InvalidOperationException(
                    CircuitBreakerStrategyConstants.Errors.SamplingDurationRequired);
            }
        }
    }

    private async Task<TResult> ExecuteConfiguredActionAsync<TResult>(CancellationToken token)
    {
        switch (ConfiguredAction)
        {
            case Func<CancellationToken, Task<TResult>> typedAction:
                return await typedAction(token);
            case Func<CancellationToken, Task<object?>> voidAction:
            {
                var voidRes = await voidAction(token);
                return (TResult)voidRes!;
            }

            default:
                throw new InvalidOperationException(
                    $"Configured action return type does not match '{typeof(TResult).Name}'.");
        }
    }

    private async Task<TResult> ExecuteFallbackWithLoggingAsync<TResult>(CancellationToken ct)
    {
        LogExecutingFallbackAction(CircuitKey!);

        var fallbackResult = await ExecuteFallbackAsync<TResult>(ct);

        await InvokeAfterExecuteAction();

        return fallbackResult;
    }

    private async Task<TResult> ExecuteFallbackAsync<TResult>(CancellationToken ct)
    {
        switch (ConfiguredFallback)
        {
            case Func<CancellationToken, Task<TResult>> typedFallback:
                return await typedFallback(ct);
            case Func<CancellationToken, Task<object?>> voidFallback:
            {
                var voidRes = await voidFallback(ct);
                return (TResult)voidRes!;
            }

            default:
                throw new InvalidOperationException(
                    $"Circuit breaker configured fallback return type does not match '{typeof(TResult).Name}'.");
        }
    }

    private CircuitBreakerState GetOrCreateCircuit(string key)
    {
        var consecutiveThreshold = ConsecutiveFailureThreshold;
        var failureRatio = FailureRatio;
        var minimumThroughput = MinimumThroughput;
        TimeSpan? samplingDuration = SamplingDurationMs.HasValue
            ? TimeSpan.FromMilliseconds(SamplingDurationMs.Value)
            : null;
        var breakDuration = TimeSpan.FromMilliseconds(DurationOfBreakMs);

        var configuration = new CircuitBreakerConfiguration(
            consecutiveThreshold,
            failureRatio,
            minimumThroughput,
            samplingDuration,
            breakDuration);
        var logger = Logger!;

        var state = CircuitBreakerState.GetOrAdd(
            PipelineRegistry,
            key,
            () => new CircuitBreakerState(configuration));

        if (state.TryReportConfigurationConflict(
                consecutiveThreshold, failureRatio, minimumThroughput, samplingDuration, breakDuration))
        {
            LogCircuitConfigurationConflict(logger);
        }

        return state;
    }

    private CircuitBreakerLifecycleCallbacks CreateLifecycleCallbacks(string key)
    {
        var logger = Logger!;
        var onBreakAction = OnBreakAction;
        var onResetAction = OnResetAction;
        var onHalfOpenAction = OnHalfOpenAction;

        return new CircuitBreakerLifecycleCallbacks(
            OnOpened: (reason, exception, duration) =>
            {
                var tag = $"{key}:{reason}";

                LogCircuitOpened(logger, tag, duration.TotalSeconds, exception?.Message);

                onBreakAction?.Invoke(
                    exception ??
                    new InvalidOperationException($"Circuit breaker opened due to handled result outcome in '{tag}'."),
                    duration);
            },
            OnClosed: reason =>
            {
                LogCircuitClosed(logger, $"{key}:{reason}");

                onResetAction?.Invoke();
            },
            OnHalfOpened: reason =>
            {
                LogCircuitHalfOpened(logger, $"{key}:{reason}");

                onHalfOpenAction?.Invoke();
            },
            OnCallbackFailure: () => LogLifecycleCallbackFailed(logger),
            OnSaturated: () => LogLifecycleSaturated(logger));
    }
}
