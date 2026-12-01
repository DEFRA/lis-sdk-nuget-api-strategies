// <copyright file="CircuitBreakerExecutionOutcome.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;

using System.Runtime.ExceptionServices;

internal readonly struct CircuitBreakerExecutionOutcome<TResult>
{
    private readonly TResult? result;
    private readonly ExceptionDispatchInfo? exception;

    private CircuitBreakerExecutionOutcome(
        TResult? result,
        ExceptionDispatchInfo? exception,
        bool isHandledException,
        bool isCircuitRejection)
    {
        this.result = result;
        this.exception = exception;
        IsHandledException = isHandledException;
        IsCircuitRejection = isCircuitRejection;
    }

    public bool IsHandledException { get; }

    public bool IsCircuitRejection { get; }

    public Exception? Exception => exception?.SourceException;

    public static CircuitBreakerExecutionOutcome<TResult> FromResult(TResult result)
    {
        return new CircuitBreakerExecutionOutcome<TResult>(result, null, false, false);
    }

    public static CircuitBreakerExecutionOutcome<TResult> FromException(
        Exception exception,
        bool isHandledException,
        bool isCircuitRejection = false)
    {
        return new CircuitBreakerExecutionOutcome<TResult>(
            default,
            ExceptionDispatchInfo.Capture(exception),
            isHandledException,
            isCircuitRejection);
    }

    public TResult GetResultOrThrow()
    {
        exception?.Throw();

        return result!;
    }
}
