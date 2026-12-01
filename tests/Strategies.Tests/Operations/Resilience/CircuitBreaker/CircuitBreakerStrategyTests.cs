// <copyright file="CircuitBreakerStrategyTests.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

// ReSharper disable AccessToModifiedClosure
// ReSharper disable NotResolvedInText
namespace Defra.Livestock.Sdk.Api.Strategies.Tests.Operations.Resilience.CircuitBreaker;

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Context;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Exceptions;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Exceptions.Base;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Operations.Resilience.CircuitBreaker.Policies;
using Defra.Livestock.Sdk.Api.Strategies.Abstractions.Validation;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Constants;
using Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker;
using Defra.Livestock.Sdk.Api.Strategies.Tests.TestFramework.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Polly.Registry;
using Shouldly;
using Xunit;

public sealed class CircuitBreakerStrategyTests : IDisposable
{
    private static readonly string[] OpeningStartedNotifications = ["opening-started"];

    private static readonly string[] QueuedTransitionNotifications =
    [
        "opening-started", "opening-finished", "recovering-half-opened", "recovering-closed",
    ];

    private readonly ResiliencePipelineRegistry<string> pipelineRegistry = new();
    private readonly ILogger<TestService> logger = Substitute.For<ILogger<TestService>>();

    public CircuitBreakerStrategyTests()
    {
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
    }

    public void Dispose()
    {
        pipelineRegistry.Dispose();
    }

    [Fact]
    public void Constructor_LeavesRatioOptionsUnconfiguredAndRetainsBreakDurationDefault()
    {
        // Arrange
        var strategy = CreateStrategy();
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;

        // Assert
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("SamplingDurationMs", flags)?.GetValue(strategy)
            .ShouldBeNull();
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("DurationOfBreakMs", flags)?.GetValue(strategy)
            .ShouldBe(30000);
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("MinimumThroughput", flags)?.GetValue(strategy)
            .ShouldBeNull();
    }

    [Fact]
    public void
        WithCircuitKey_WhenActionDescriptionNotProvided_SetsCircuitKeyTargetDescriptionAndDefaultActionDescription()
    {
        // Arrange
        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;

        // Act
        strategy.WithCircuitKey("my-circuit-key");

        // Assert
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("CircuitKey", flags)?.GetValue(strategy)
            .ShouldBe("my-circuit-key");
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("TargetDescription", flags)?.GetValue(strategy)
            .ShouldBe("circuit-breaker-my-circuit-key");
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("ActionDescription", flags)?.GetValue(strategy)
            .ShouldBe("Circuit Breaker Scoped Action");
    }

    [Fact]
    public void WithCircuitKey_WhenActionDescriptionAlreadyProvided_DoesNotOverwriteActionDescription()
    {
        // Arrange
        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithActionDescription("Custom Action Description");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;

        // Act
        strategy.WithCircuitKey("my-circuit-key");

        // Assert
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("CircuitKey", flags)?.GetValue(strategy)
            .ShouldBe("my-circuit-key");
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("TargetDescription", flags)?.GetValue(strategy)
            .ShouldBe("circuit-breaker-my-circuit-key");
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("ActionDescription", flags)?.GetValue(strategy)
            .ShouldBe("Custom Action Description");
    }

    [Fact]
    public void WithPolicy_ExecutesPolicyAndReturnsSelf()
    {
        // Arrange
        var strategy = CreateStrategy();
        var policy = Substitute.For<ICircuitBreakerPolicy>();

        // Act
        var result = strategy.WithPolicy(policy);

        // Assert
        result.ShouldBe(strategy);
        policy.Received(1).Execute(strategy);
    }

    [Fact]
    public void WithPolicy_WhenCustomPolicyModifiesStrategy_AppliesModifications()
    {
        // Arrange
        var strategy = CreateStrategy();
        var policy = Substitute.For<ICircuitBreakerPolicy>();
        policy.When(p => p.Execute(strategy)).Do(_ => { strategy.WithConsecutiveFailureThreshold(7); });

        // Act
        strategy.WithPolicy(policy);

        // Assert
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(CircuitBreakerStrategy<TestService>).GetProperty("ConsecutiveFailureThreshold", flags)
            ?.GetValue(strategy)
            .ShouldBe(7);
    }

    [Fact]
    public void FluentSetters_WithInvalidArguments_ShouldThrow()
    {
        // Arrange
        var strategy = CreateStrategy();

        // Act & Assert
        Should.Throw<ArgumentException>(() => strategy.WithCircuitKey(string.Empty));
        Should.Throw<ArgumentNullException>(() => strategy.WithPolicy(null!));
        Should.Throw<ArgumentNullException>(() => strategy.WithAction(null!));
        Should.Throw<ArgumentNullException>(() => strategy.WithAction<string>(null!));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithConsecutiveFailureThreshold(0));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithFailureRatio(0));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithFailureRatio(1.1));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithFailureRatio(double.NaN));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithFailureRatio(double.PositiveInfinity));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithFailureRatio(double.NegativeInfinity));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithSamplingDuration(0));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithMinimumThroughput(0));
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithMinimumThroughput(1));
        strategy.WithMinimumThroughput(2);
        typeof(CircuitBreakerStrategy<TestService>)
            .GetProperty("MinimumThroughput", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(strategy).ShouldBe(2);
        Should.Throw<ArgumentOutOfRangeException>(() => strategy.WithDurationOfBreak(0));
        Should.Throw<ArgumentNullException>(() => { strategy.WithHandledException((Func<Exception, bool>)null!); });
        Should.Throw<ArgumentNullException>(() =>
        {
            strategy.WithHandledException((Func<Exception, CancellationToken, bool>)null!);
        });
        Should.Throw<ArgumentNullException>(() => { strategy.WithExcludedException((Func<Exception, bool>)null!); });
        Should.Throw<ArgumentNullException>(() =>
        {
            strategy.WithExcludedException((Func<Exception, CancellationToken, bool>)null!);
        });
        Should.Throw<ArgumentNullException>(() => strategy.WithHandledResult<int>(null!));
        Should.Throw<ArgumentNullException>(() => strategy.WithFallback(null!));
        Should.Throw<ArgumentNullException>(() => strategy.WithFallback<string>(null!));
        Should.Throw<ArgumentNullException>(() => strategy.OnBreak(null!));
        Should.Throw<ArgumentNullException>(() => strategy.OnReset(null!));
        Should.Throw<ArgumentNullException>(() => strategy.OnHalfOpen(null!));
    }

    [Fact]
    public async Task Execute_WhenLoggerNull_ThrowsInvalidOperationException()
    {
        // Arrange
        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithActionDescription("Test")
            .WithCancellationToken(CancellationToken.None)
            .WithConsecutiveFailureThreshold(3)
            .WithAction(_ => Task.CompletedTask);

        // Act
        var ex = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        // Assert
        ex.Message.ShouldBe(StrategyConstants.Errors.LoggerRequired);
    }

    [Fact]
    public async Task Execute_WhenCancellationTokenNull_ThrowsInvalidOperationException()
    {
        // Arrange
        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithLogger(logger)
            .WithActionDescription("Test")
            .WithConsecutiveFailureThreshold(3)
            .WithAction(_ => Task.CompletedTask);

        // Act
        var ex = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        // Assert
        ex.Message.ShouldBe(StrategyConstants.Errors.CancellationTokenRequired);
    }

    [Fact]
    public async Task Execute_WhenActionDescriptionNotProvided_SetsDefaultActionDescriptionAndExecutesSuccessfully()
    {
        // Arrange
        var actionExecuted = false;

        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithLogger(logger)
            .WithCancellationToken(CancellationToken.None)
            .WithCircuitKey("TestKey")
            .WithConsecutiveFailureThreshold(3)
            .WithAction(_ =>
            {
                actionExecuted = true;
                return Task.CompletedTask;
            });

        // Act
        await strategy.Execute();

        // Assert
        actionExecuted.ShouldBeTrue();
    }

    [Fact]
    public async Task Execute_WhenCircuitKeyNull_ThrowsInvalidOperationException()
    {
        // Arrange
        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithLogger(logger)
            .WithCancellationToken(CancellationToken.None)
            .WithActionDescription("Test")
            .WithConsecutiveFailureThreshold(3)
            .WithAction(_ => Task.CompletedTask);

        // Act
        var ex = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        // Assert
        ex.Message.ShouldBe("Circuit key must be provided for this operation");
    }

    [Fact]
    public async Task Execute_WhenNoActionConfigured_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("no-action-key")
            .WithConsecutiveFailureThreshold(3);

        // Act
        var ex = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        // Assert
        ex.Message.ShouldBe("Circuit breaker action to execute is required for this operation");
    }

    [Fact]
    public async Task Execute_WhenNoThresholdConfigured_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("no-threshold-key")
            .WithAction(_ => Task.CompletedTask);

        // Act
        var ex = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        ex.Message.ShouldBe("Circuit breaker must be configured with at least one threshold");
    }

    [Fact]
    public async Task Execute_WhenFailureRatioConfiguredWithoutMinimumThroughput_ThrowsInvalidOperationException()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("ratio-without-throughput")
            .WithFailureRatio(0.5)
            .WithSamplingDuration(10000)
            .WithAction(_ => Task.CompletedTask);

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        // Assert
        exception.Message.ShouldBe("Circuit breaker minimum throughput is required for this operation");
    }

    [Fact]
    public async Task Execute_WhenFailureRatioConfiguredWithoutSamplingDuration_ThrowsInvalidOperationException()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("ratio-without-sampling-duration")
            .WithFailureRatio(0.5)
            .WithMinimumThroughput(10)
            .WithAction(_ => Task.CompletedTask);

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);

        // Assert
        exception.Message.ShouldBe("Circuit breaker sampling duration is required for this operation");
    }

    [Fact]
    public async Task Execute_VoidAction_SuccessfulExecution()
    {
        // Arrange
        var actionExecuted = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("void-success-key")
            .WithConsecutiveFailureThreshold(3)
            .WithAction(_ =>
            {
                actionExecuted = true;
                return Task.CompletedTask;
            });

        // Act
        await strategy.Execute();

        // Assert
        actionExecuted.ShouldBeTrue();
    }

    [Fact]
    public async Task Execute_GenericAction_SuccessfulExecution()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("generic-success-key")
            .WithConsecutiveFailureThreshold(3)
            .WithAction(_ => Task.FromResult("result-value"));

        // Act
        var result = await strategy.Execute<string>();

        // Assert
        result.ShouldBe("result-value");
    }

    [Fact]
    public async Task Execute_ConsecutiveFailures_OpensCircuitAndThrowsCircuitBreakerOpenException()
    {
        // Arrange
        var onBreakCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("consecutive-fail-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction(_ => throw new HttpRequestException("boom"));

        // Act & Assert
        // Call 1: fails
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'consecutive-fail-key' encountered handled failure");

        // Call 2: fails and trips circuit
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);

        onBreakCalled.ShouldBeTrue();

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'consecutive-fail-key:consecutive' opened for 5s due to error: boom");

        // Call 3: circuit is now OPEN
        var ex = await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);

        ex.Message.ShouldBe("Circuit breaker 'consecutive-fail-key' is open. Requests are temporarily blocked.");

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'consecutive-fail-key' is open for action 'testaction'");
    }

    [Fact]
    public async Task Execute_WhenCircuitOpen_ExecutesFallback()
    {
        // Arrange
        var fallbackCount = 0;

        var strategy = CreateStrategy()
            .WithCircuitKey("fallback-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .WithAction<string>(_ => throw new HttpRequestException("backend error"))
            .WithFallback<string>(_ =>
            {
                fallbackCount++;
                return Task.FromResult("fallback-data");
            });

        // Act
        // Call 1 fails and trips the circuit; later calls execute the fallback while it is open.
        var result1 = await strategy.Execute<string>();
        var result2 = await strategy.Execute<string>();

        // Call 3: circuit remains OPEN and executes the fallback.
        var result3 = await strategy.Execute<string>();

        // Assert
        result1.ShouldBe("fallback-data");
        result2.ShouldBe("fallback-data");
        result3.ShouldBe("fallback-data");

        fallbackCount.ShouldBe(3);

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'fallback-key' encountered handled failure",
            count: 1);

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'fallback-key' is open for action 'testaction'",
            count: 2);

        logger.ShouldHaveReceived(
            LogLevel.Information,
            "Circuit breaker 'fallback-key' Executing fallback action",
            count: 3);
    }

    [Fact]
    public async Task Execute_VoidAction_WhenCircuitOpen_ExecutesFallback()
    {
        // Arrange
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("void-fallback-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => throw new HttpRequestException("backend error"))
            .WithFallback(_ =>
            {
                fallbackCalled = true;
                return Task.CompletedTask;
            });

        // Act
        await strategy.Execute();

        // Assert
        fallbackCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task Execute_WhenUnhandledExceptionThrown_DoesNotExecuteFallbackAndRethrows()
    {
        // Arrange
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("unhandled-ex-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<ArgumentException>()
            .WithAction<string>(_ => throw new InvalidOperationException("unhandled"))
            .WithFallback<string>(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult("fallback");
            });

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(strategy.Execute<string>);

        fallbackCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task Execute_WhenHandledResultPredicateMatches_TriggersCircuitFailure()
    {
        // Arrange
        Exception? onBreakException = null;

        var strategy = CreateStrategy()
            .WithCircuitKey("handled-result-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithHandledResult<int>(res => res == 500)
            .OnBreak((exception, _) => onBreakException = exception)
            .WithAction(_ => Task.FromResult(500));

        // Act
        var res1 = await strategy.Execute<int>();
        var res2 = await strategy.Execute<int>();

        // Assert
        res1.ShouldBe(500);
        res2.ShouldBe(500);

        onBreakException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe(
            "Circuit breaker opened due to handled result outcome in 'handled-result-key:consecutive'.");

        // Next call should be blocked by circuit breaker
        var strategy2 = CreateStrategy()
            .WithCircuitKey("handled-result-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithAction(_ => Task.FromResult(200));

        var ex = await Should.ThrowAsync<CircuitBreakerOpenException>(strategy2.Execute<int>);

        ex.Message.ShouldBe("Circuit breaker 'handled-result-key' is open. Requests are temporarily blocked.");
    }

    [Fact]
    public async Task Execute_RatioBased_OpensCircuitWhenRatioExceeded()
    {
        // Arrange
        var onBreakCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("ratio-circuit-key")
            .WithFailureRatio(0.5)
            .WithSamplingDuration(10000)
            .WithMinimumThroughput(2)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction(_ => throw new HttpRequestException("failed"));

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);

        onBreakCalled.ShouldBeTrue();

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'ratio-circuit-key:ratio' opened for 5s due to error: failed");

        var ex = await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);

        ex.Message.ShouldBe("Circuit breaker 'ratio-circuit-key' is open. Requests are temporarily blocked.");
    }

    [Fact]
    public async Task Execute_LifecycleHooksAndValidation_ShouldBeExecuted()
    {
        // Arrange
        var beforeCalled = false;
        var afterCalled = false;
        var validateCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("hooks-key")
            .WithConsecutiveFailureThreshold(3)
            .WithBeforeExecute(() =>
            {
                beforeCalled = true;
                return Task.CompletedTask;
            })
            .WithAfterExecute(() =>
            {
                afterCalled = true;
                return Task.CompletedTask;
            })
            .WithRequestValidation(() =>
            {
                validateCalled = true;
                return Task.FromResult(new RequestValidationResult(Array.Empty<RequestValidationFailure>()));
            })
            .WithAction(_ => Task.FromResult(42));

        // Act
        var result = await strategy.Execute<int>();

        // Assert
        result.ShouldBe(42);
        beforeCalled.ShouldBeTrue();
        afterCalled.ShouldBeTrue();
        validateCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task Execute_RequiresAuthenticatedOperator_WhenNotAuthenticated_Throws()
    {
        // Arrange
        var operatorContext = Substitute.For<IOperatorContext>();

        operatorContext.HasAuthenticatedOperator.Returns(false);

        var strategy = CreateStrategy()
            .WithCircuitKey("auth-key")
            .WithConsecutiveFailureThreshold(3)
            .WithOperatorContext(operatorContext)
            .WithRequiresAuthenticatedOperator()
            .WithAction(_ => Task.CompletedTask);

        // Act & Assert
        await Should.ThrowAsync<UnauthorizedAccessException>(strategy.Execute);
    }

    [Fact]
    public async Task Execute_CircuitRecovery_TriggersOnHalfOpenAndOnResetAndLogs()
    {
        // Arrange
        var onHalfOpenCalled = false;
        var onResetCalled = false;
        var fail = true;

        var strategy = CreateStrategy()
            .WithCircuitKey("recovery-circuit-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(500) // 500ms break (Polly minimum)
            .WithHandledException<HttpRequestException>()
            .OnHalfOpen(() => onHalfOpenCalled = true)
            .OnReset(() => onResetCalled = true)
            .WithAction(_ => fail
                ? throw new HttpRequestException("temporary failure")
                : Task.FromResult("recovered"));

        // Act & Assert
        // Calls 1 and 2: fail and trip circuit
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute<string>);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute<string>);

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'recovery-circuit-key:consecutive' opened for 0.5s due to error: temporary failure");

        // Wait for break duration to elapse so circuit enters Half-Open on next call
        await Task.Delay(600, TestContext.Current.CancellationToken);

        // Call 3: probe succeeds -> transitions from Half-Open to Closed
        fail = false;

        var result = await strategy.Execute<string>();

        result.ShouldBe("recovered");

        onHalfOpenCalled.ShouldBeTrue();
        onResetCalled.ShouldBeTrue();

        logger.ShouldHaveReceived(
            LogLevel.Information,
            "Circuit breaker 'recovery-circuit-key:consecutive' entered half-open state");

        logger.ShouldHaveReceived(
            LogLevel.Information,
            "Circuit breaker 'recovery-circuit-key:consecutive' reset to closed");
    }

    [Fact]
    public async Task Execute_WithHandledExceptionPredicate_HandlesMatchingAndIgnoresNonMatching()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("predicate-ex-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithHandledException(ex => ex is HttpRequestException hre && hre.Message.Contains("handled"))
            .WithAction<string>(_ => throw new HttpRequestException("not-a-match"))
            .WithFallback<string>(_ => Task.FromResult("fallback-executed"));

        // Act & Assert
        // When exception does not match predicate, fallback should not be executed and exception is rethrown
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute<string>);

        // Arrange matching strategy
        var matchingStrategy = CreateStrategy()
            .WithCircuitKey("predicate-ex-matching-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithHandledException(ex => ex is HttpRequestException hre && hre.Message.Contains("handled"))
            .WithAction<string>(_ => throw new HttpRequestException("handled error"))
            .WithFallback<string>(_ => Task.FromResult("fallback-executed"));

        // Act
        var result = await matchingStrategy.Execute<string>();

        // Assert
        result.ShouldBe("fallback-executed");
    }

    [Fact]
    public async Task Execute_WhenActionTypeMismatch_ThrowsInvalidOperationException()
    {
        // Arrange
        // Configured as void action (Task), but executed with generic Execute<int>()
        // In this case, void action returns null, casting null to int throws or configuredAction is Func<CancellationToken, Task<object?>>
        // Let's test configuredAction is Func<CancellationToken, Task<string>> but Execute<int>() is called
        var strategy = CreateStrategy()
            .WithCircuitKey("mismatch-key")
            .WithConsecutiveFailureThreshold(2)
            .WithAction(_ => Task.FromResult("string-result"));

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(strategy.Execute<int>);
    }

    [Fact]
    public async Task Execute_WhenFallbackTypeMismatch_ThrowsInvalidOperationException()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("fallback-mismatch-key")
            .WithConsecutiveFailureThreshold(1)
            .WithHandledException<HttpRequestException>()
            .WithAction<int>(_ => throw new HttpRequestException("error"))
            .WithFallback<string>(_ => Task.FromResult("string-fallback"));

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(strategy.Execute<int>);
    }

    [Fact]
    public async Task Execute_WithFailureRatioAndNoSamplingOptions_ThrowsForMissingThroughput()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("defaults-timing-key")
            .WithFailureRatio(0.5)
            .WithAction(_ => Task.FromResult("ok"));

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(strategy.Execute<string>);

        // Assert
        exception.Message.ShouldBe("Circuit breaker minimum throughput is required for this operation");
    }

    [Fact]
    public async Task Execute_WithMinimumThroughputTwo_UsesConfiguredRatioThreshold()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("minimum-throughput-two")
            .WithFailureRatio(1)
            .WithSamplingDuration(10000)
            .WithMinimumThroughput(2)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => throw new HttpRequestException("ratio failure"));

        // Act
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);

        // Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);
    }

    [Fact]
    public async Task Execute_WhenConsecutiveThresholdIsOne_OpensOnFirstFailure()
    {
        // Arrange
        var onBreakCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("threshold-one-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction(_ => throw new HttpRequestException("fail immediately"));

        // Act & Assert
        // Call 1 fails and immediately trips the circuit.
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);

        // Call 2 is rejected because the circuit is already open.
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);

        onBreakCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task Execute_WhenSuccessOccursBetweenFailures_ResetsConsecutiveFailureCount()
    {
        // Arrange
        var actionCallCount = 0;
        var strategy = CreateStrategy()
            .WithCircuitKey("consecutive-reset-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ =>
            {
                actionCallCount++;
                if (actionCallCount is 1 or 3 or 5 or 6)
                {
                    throw new HttpRequestException("intermittent failure");
                }

                return Task.CompletedTask;
            });

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await strategy.Execute();
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await strategy.Execute();
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);

        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);
        actionCallCount.ShouldBe(6);
    }

    [Fact]
    public async Task Execute_WhenBreakDurationExpires_AllowsOnlyOneHalfOpenProbe()
    {
        // Arrange
        var actionCallCount = 0;
        var onHalfOpenCalled = false;
        var onResetCalled = false;
        var probeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = CreateStrategy()
            .WithCircuitKey("half-open-probe-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(25)
            .WithHandledException<HttpRequestException>()
            .OnHalfOpen(() => onHalfOpenCalled = true)
            .OnReset(() => onResetCalled = true)
            .WithAction(async _ =>
            {
                if (Interlocked.Increment(ref actionCallCount) == 1)
                {
                    throw new HttpRequestException("initial failure");
                }

                probeStarted.SetResult(true);
                await releaseProbe.Task;
            });

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var probeExecution = strategy.Execute();
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);

        releaseProbe.SetResult(true);
        await probeExecution;

        onHalfOpenCalled.ShouldBeTrue();
        onResetCalled.ShouldBeTrue();
        actionCallCount.ShouldBe(2);
    }

    [Fact]
    public async Task Execute_WhenStrategiesShareCircuitKey_SharesConsecutiveBreakerState()
    {
        // Arrange
        var firstStrategy = CreateStrategy()
            .WithCircuitKey("shared-consecutive-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => throw new HttpRequestException("first operation failure"));
        var secondStrategy = CreateStrategy()
            .WithCircuitKey("shared-consecutive-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => throw new HttpRequestException("second operation failure"));

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(firstStrategy.Execute);
        await Should.ThrowAsync<HttpRequestException>(secondStrategy.Execute);
        await Should.ThrowAsync<CircuitBreakerOpenException>(firstStrategy.Execute);
    }

    [Fact]
    public async Task Execute_WhenBothThresholdsConfigured_RatioCanOpenSharedCircuit()
    {
        // Arrange
        var call = 0;
        var strategy = CreateStrategy()
            .WithCircuitKey("combined-ratio-key")
            .WithConsecutiveFailureThreshold(5)
            .WithFailureRatio(0.5)
            .WithMinimumThroughput(3)
            .WithSamplingDuration(30000)
            .WithDurationOfBreak(5000)
            .WithHandledResult<int>(result => result == 500)
            .WithAction(_ => Task.FromResult(++call == 2 ? 200 : 500));

        // Act & Assert
        (await strategy.Execute<int>()).ShouldBe(500);
        (await strategy.Execute<int>()).ShouldBe(200);
        (await strategy.Execute<int>()).ShouldBe(500);
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute<int>);
        call.ShouldBe(3);
        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'combined-ratio-key:ratio' opened for 5s due to error: (null)");
    }

    [Fact]
    public async Task Execute_WhenRatioSamplesExpire_RequiresNewMinimumThroughput()
    {
        // Arrange
        var call = 0;
        var strategy = CreateStrategy()
            .WithCircuitKey("expired-ratio-samples-key")
            .WithFailureRatio(0.5)
            .WithMinimumThroughput(2)
            .WithSamplingDuration(100)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => ++call == 1
                ? Task.CompletedTask
                : throw new HttpRequestException("failure"));

        // Act & Assert
        await strategy.Execute();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);
        call.ShouldBe(3);
    }

    [Fact]
    public async Task Execute_WhenUnhandledExceptionOccurs_ResetsConsecutiveFailureCount()
    {
        // Arrange
        var call = 0;
        var strategy = CreateStrategy()
            .WithCircuitKey("unhandled-reset-key")
            .WithConsecutiveFailureThreshold(2)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ =>
            {
                if (++call == 2)
                {
                    throw new InvalidOperationException("unhandled");
                }

                throw new HttpRequestException("failure");
            });

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<InvalidOperationException>(strategy.Execute);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);
        call.ShouldBe(4);
    }

    [Fact]
    public async Task Execute_WhenOldCallFinishesAfterRecovery_DoesNotAffectRecoveredCircuit()
    {
        // Arrange
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = CreateStrategy()
            .WithCircuitKey("stale-outcome-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(25)
            .WithHandledException<HttpRequestException>()
            .WithAction(async _ =>
            {
                started.SetResult(true);
                await release.Task;
                throw new HttpRequestException("old failure");
            });
        var failure = CreateStrategy()
            .WithCircuitKey("stale-outcome-key")
            .WithConsecutiveFailureThreshold(1)
            .WithAction(_ => throw new HttpRequestException("opening failure"));
        var success = CreateStrategy()
            .WithCircuitKey("stale-outcome-key")
            .WithConsecutiveFailureThreshold(1)
            .WithAction(_ => Task.CompletedTask);

        // Act & Assert
        var oldCall = slow.Execute();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await Should.ThrowAsync<HttpRequestException>(failure.Execute);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await success.Execute();
        release.SetResult(true);
        await Should.ThrowAsync<HttpRequestException>(() => oldCall);
        await success.Execute();
    }

    [Fact]
    public async Task Execute_WhenHalfOpenProbeFails_ReopensCircuit()
    {
        // Arrange
        var breaks = 0;
        var halfOpens = 0;
        var strategy = CreateStrategy()
            .WithCircuitKey("failed-probe-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(100)
            .WithHandledException<HttpRequestException>()
            .OnBreak((_, _) => breaks++)
            .OnHalfOpen(() => halfOpens++)
            .WithAction(_ => throw new HttpRequestException("failure"));

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);
        breaks.ShouldBe(2);
        halfOpens.ShouldBe(1);
    }

    [Fact]
    public async Task Execute_WhenFailuresCompleteConcurrently_OpensOnlyOnce()
    {
        // Arrange
        var started = 0;
        var breaks = 0;
        var allStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = CreateStrategy()
            .WithCircuitKey("concurrent-failures-key")
            .WithConsecutiveFailureThreshold(5)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .OnBreak((_, _) => Interlocked.Increment(ref breaks))
            .WithAction(async _ =>
            {
                if (Interlocked.Increment(ref started) == 5)
                {
                    allStarted.SetResult(true);
                }

                await release.Task;
                throw new HttpRequestException("failure");
            });

        // Act & Assert
        var calls = Enumerable.Range(0, 5).Select(_ => strategy.Execute()).ToArray();
        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        release.SetResult(true);
        await Should.ThrowAsync<HttpRequestException>(() => Task.WhenAll(calls));
        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);
        breaks.ShouldBe(1);
    }

    [Fact]
    public async Task Execute_WhenRatioBreakerIsConfigured_ConsecutiveFailuresStillOpenCircuit()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("combined-breakers-key")
            .WithConsecutiveFailureThreshold(5)
            .WithFailureRatio(1)
            .WithMinimumThroughput(1000)
            .WithSamplingDuration(30000)
            .WithDurationOfBreak(5000)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => Task.CompletedTask);

        await strategy.Execute();

        strategy.WithAction(_ => throw new HttpRequestException("backend error"));

        // Act & Assert
        for (var failureCount = 0; failureCount < 5; failureCount++)
        {
            await Should.ThrowAsync<HttpRequestException>(strategy.Execute);
        }

        await Should.ThrowAsync<CircuitBreakerOpenException>(strategy.Execute);

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker 'combined-breakers-key:consecutive' opened for 5s due to error: backend error");
    }

    [Fact]
    public async Task Execute_WithHandledResultNonMatching_ReturnsResultWithoutBreaking()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("handled-result-no-match-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledResult<int>(res => res == 500)
            .WithAction(_ => Task.FromResult(200));

        // Act
        var result = await strategy.Execute<int>();

        // Assert
        result.ShouldBe(200);
    }

    [Fact]
    public async Task Execute_WithExplicitCircuitKey_ExecutesSuccessfully()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("explicit-key")
            .WithConsecutiveFailureThreshold(2)
            .WithAction(_ => Task.FromResult("explicit-key-result"));

        // Act
        var result = await strategy.Execute<string>();

        // Assert
        result.ShouldBe("explicit-key-result");
    }

    [Fact]
    public async Task Execute_WhenCallerCancelsToken_DoesNotTripCircuit()
    {
        // Arrange
        var onBreakCalled = false;
        using var cts = new CancellationTokenSource();

        await cts.CancelAsync();

        var strategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithLogger(logger)
            .WithCancellationToken(cts.Token)
            .WithActionDescription("CanceledAction")
            .WithCircuitKey("cancellation-test-key")
            .WithConsecutiveFailureThreshold(2)
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction(ct =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        // Act & Assert
        // Consecutive calls with caller cancellation should throw OperationCanceledException but NOT trip the circuit
        await Should.ThrowAsync<OperationCanceledException>(strategy.Execute);
        await Should.ThrowAsync<OperationCanceledException>(strategy.Execute);
        await Should.ThrowAsync<OperationCanceledException>(strategy.Execute);

        onBreakCalled.ShouldBeFalse();

        // Now execute with a non-canceled token to verify the circuit is still healthy and closed
        var healthyStrategy = new CircuitBreakerStrategy<TestService>(pipelineRegistry)
            .WithLogger(logger)
            .WithCancellationToken(CancellationToken.None)
            .WithActionDescription("HealthyAction")
            .WithCircuitKey("cancellation-test-key")
            .WithConsecutiveFailureThreshold(2)
            .WithAction(_ => Task.FromResult("healthy-success"));

        var healthyResult = await healthyStrategy.Execute<string>();

        healthyResult.ShouldBe("healthy-success");
    }

    [Fact]
    public async Task Execute_WhenExcludedExceptionTypeThrown_DoesNotTripCircuitAndDoesNotExecuteFallback()
    {
        // Arrange
        var onBreakCalled = false;
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("excluded-type-key")
            .WithConsecutiveFailureThreshold(2)
            .WithExcludedException<NotSupportedException>()
            .WithFallback(_ =>
            {
                fallbackCalled = true;
                return Task.CompletedTask;
            })
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction(_ => throw new NotSupportedException("excluded not supported error"));

        // Act & Assert
        // Consecutive calls with excluded exception should throw NotSupportedException directly
        await Should.ThrowAsync<NotSupportedException>(strategy.Execute);
        await Should.ThrowAsync<NotSupportedException>(strategy.Execute);
        await Should.ThrowAsync<NotSupportedException>(strategy.Execute);

        onBreakCalled.ShouldBeFalse();
        fallbackCalled.ShouldBeFalse();

        // Verify circuit is still closed and healthy
        var healthyStrategy = CreateStrategy()
            .WithCircuitKey("excluded-type-key")
            .WithConsecutiveFailureThreshold(2)
            .WithAction(_ => Task.FromResult("healthy"));

        var healthyResult = await healthyStrategy.Execute<string>();
        healthyResult.ShouldBe("healthy");
    }

    [Fact]
    public async Task Execute_WhenExcludedExceptionPredicateMatched_DoesNotTripCircuitAndDoesNotExecuteFallback()
    {
        // Arrange
        var onBreakCalled = false;
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("excluded-predicate-key")
            .WithConsecutiveFailureThreshold(2)
            .WithExcludedException(ex =>
                ex is TimeoutException && ex.Message.Contains("skip-breaker", StringComparison.Ordinal))
            .WithFallback<string>(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult("fallback");
            })
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction<string>(_ => throw new TimeoutException("skip-breaker: custom timeout"));

        // Act & Assert
        await Should.ThrowAsync<TimeoutException>(strategy.Execute<string>);
        await Should.ThrowAsync<TimeoutException>(strategy.Execute<string>);
        await Should.ThrowAsync<TimeoutException>(strategy.Execute<string>);

        onBreakCalled.ShouldBeFalse();
        fallbackCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task Execute_WhenExcludedExceptionPrecedenceOverHandledException_ExclusionWins()
    {
        // Arrange
        var onBreakCalled = false;
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("precedence-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<Exception>()
            .WithExcludedException<NotFiniteNumberException>()
            .WithFallback<string>(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult("fallback");
            })
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction<string>(_ => throw new NotFiniteNumberException("not finite"));

        // Act & Assert
        // Excluded exception should bypass fallback and not trip circuit despite WithHandledException<Exception>()
        await Should.ThrowAsync<NotFiniteNumberException>(strategy.Execute<string>);
        await Should.ThrowAsync<NotFiniteNumberException>(strategy.Execute<string>);
        await Should.ThrowAsync<NotFiniteNumberException>(strategy.Execute<string>);

        onBreakCalled.ShouldBeFalse();
        fallbackCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task Execute_WhenHandledExceptionPredicateWithCancellationToken_Matches_ExecutesFallback()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("predicate-ct-handled-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException((ex, ct) => ex is HttpRequestException && !ct.IsCancellationRequested)
            .WithAction<string>(_ => throw new HttpRequestException("handled error"))
            .WithFallback<string>(_ => Task.FromResult("fallback-executed"));

        // Act
        var result = await strategy.Execute<string>();

        // Assert
        result.ShouldBe("fallback-executed");
    }

    [Fact]
    public async Task Execute_WhenHandledExceptionPredicateWithCancellationToken_DoesNotMatch_RethrowsException()
    {
        // Arrange
        var strategy = CreateStrategy()
            .WithCircuitKey("predicate-ct-unhandled-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException((ex, ct) => ex is HttpRequestException && ct.IsCancellationRequested)
            .WithAction<string>(_ => throw new HttpRequestException("unhandled error"))
            .WithFallback<string>(_ => Task.FromResult("fallback-executed"));

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute<string>);
    }

    [Fact]
    public async Task Execute_WhenExcludedExceptionPredicateWithCancellationToken_Matches_ExclusionWins()
    {
        // Arrange
        var onBreakCalled = false;
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("predicate-ct-excluded-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<Exception>()
            .WithExcludedException((ex, ct) => ex is NotFiniteNumberException && !ct.IsCancellationRequested)
            .WithFallback<string>(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult("fallback");
            })
            .OnBreak((_, _) => onBreakCalled = true)
            .WithAction<string>(_ => throw new NotFiniteNumberException("not finite"));

        // Act & Assert
        await Should.ThrowAsync<NotFiniteNumberException>(strategy.Execute<string>);
        await Should.ThrowAsync<NotFiniteNumberException>(strategy.Execute<string>);

        onBreakCalled.ShouldBeFalse();
        fallbackCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task Execute_WhenDefaultExcludedExceptionThrown_DoesNotTripCircuitAndDoesNotExecuteFallback()
    {
        // Arrange
        Exception[] defaultExcludedExceptions =
        [
            new TestStrategyPreConditionException("precondition error"),
            new BusinessRuleException("business rule error"),
            new ConflictRuleException("conflict rule error"),
            new EntityNotFoundException("entity not found error"),
            new ExistenceRuleException("existence rule error"),
            new ReferenceRuleException("reference rule error"),
            new RequestValidationException("request validation error"),
            new SoapSchemaBuilderException("soap schema builder error"),
            new ArgumentException("arg error"),
#pragma warning disable S3928
            new ArgumentNullException("null arg error"),
            new ArgumentOutOfRangeException("range error"),
#pragma warning restore S3928
            new InvalidOperationException("invalid op error"),
            new UnauthorizedAccessException("unauthorized error"),
        ];

        foreach (var exception in defaultExcludedExceptions)
        {
            var onBreakCalled = false;
            var fallbackCalled = false;

            var strategy = CreateStrategy()
                .WithCircuitKey($"default-excluded-{exception.GetType().Name}")
                .WithConsecutiveFailureThreshold(2)
                .WithFallback(_ =>
                {
                    fallbackCalled = true;
                    return Task.CompletedTask;
                })
                .OnBreak((_, _) => onBreakCalled = true)
                .WithAction(_ => throw exception);

            // Act & Assert
            // Consecutive calls with default excluded exception should throw directly without tripping circuit or executing fallback
            var thrown1 = await Should.ThrowAsync<Exception>(strategy.Execute);

            thrown1.GetType().ShouldBe(exception.GetType());

            var thrown2 = await Should.ThrowAsync<Exception>(strategy.Execute);

            thrown2.GetType().ShouldBe(exception.GetType());

            var thrown3 = await Should.ThrowAsync<Exception>(strategy.Execute);

            thrown3.GetType().ShouldBe(exception.GetType());

            onBreakCalled.ShouldBeFalse();
            fallbackCalled.ShouldBeFalse();

            // Verify circuit remains closed and healthy
            var healthyStrategy = CreateStrategy()
                .WithCircuitKey($"default-excluded-{exception.GetType().Name}")
                .WithConsecutiveFailureThreshold(2)
                .WithAction(_ => Task.FromResult("healthy"));

            var healthyResult = await healthyStrategy.Execute<string>();

            healthyResult.ShouldBe("healthy");
        }
    }

    [Fact]
    public async Task Execute_WhenStrategiesShareCircuitKey_UsesEachRequestsExceptionPredicates()
    {
        // Arrange
        var firstStrategy = CreateStrategy()
            .WithCircuitKey("request-classification-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<IOException>()
            .WithAction<string>(_ => throw new IOException("first request failure"));

        var secondStrategy = CreateStrategy()
            .WithCircuitKey("request-classification-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<HttpRequestException>()
            .WithAction<string>(_ => throw new IOException("second request failure"));

        // Act & Assert
        await Should.ThrowAsync<IOException>(firstStrategy.Execute<string>);
        await Should.ThrowAsync<IOException>(secondStrategy.Execute<string>);
        await Should.ThrowAsync<IOException>(firstStrategy.Execute<string>);
        await Should.ThrowAsync<IOException>(firstStrategy.Execute<string>);

        await Should.ThrowAsync<CircuitBreakerOpenException>(firstStrategy.Execute<string>);
    }

    [Fact]
    public async Task Execute_WhenStrategiesShareCircuitKey_UsesEachRequestsResultPredicates()
    {
        // Arrange
        var first = CreateStrategy()
            .WithCircuitKey("request-result-classification-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledResult<int>(value => value == 5)
            .WithAction(_ => Task.FromResult(5));

        var second = CreateStrategy()
            .WithCircuitKey("request-result-classification-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledResult<int>(value => value == 6)
            .WithAction(_ => Task.FromResult(5));

        // Act & Assert
        (await first.Execute<int>()).ShouldBe(5);
        (await second.Execute<int>()).ShouldBe(5);
        (await first.Execute<int>()).ShouldBe(5);
        (await first.Execute<int>()).ShouldBe(5);

        await Should.ThrowAsync<CircuitBreakerOpenException>(first.Execute<int>);
    }

    [Fact]
    public async Task
        Execute_WhenStrategiesShareCircuitKeyAcrossResultTypes_AccumulatesFailuresAndBlocksVoidOperations()
    {
        // Arrange
        var typedStrategy = CreateStrategy()
            .WithCircuitKey("shared-result-types-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<HttpRequestException>()
            .WithAction<int>(_ => throw new HttpRequestException("typed failure"));

        var voidStrategy = CreateStrategy()
            .WithCircuitKey("shared-result-types-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => Task.FromException(new HttpRequestException("void failure")));

        // Act
        await Should.ThrowAsync<HttpRequestException>(typedStrategy.Execute<int>);
        await Should.ThrowAsync<HttpRequestException>(voidStrategy.Execute);

        // Assert
        await Should.ThrowAsync<CircuitBreakerOpenException>(typedStrategy.Execute<int>);
        await Should.ThrowAsync<CircuitBreakerOpenException>(voidStrategy.Execute);
    }

    [Fact]
    public async Task
        Execute_WhenStrategiesShareCircuitKeyAcrossResultTypes_UsesRequestResultPredicatesAndFirstConfiguration()
    {
        // Arrange
        var typedStrategy = CreateStrategy()
            .WithCircuitKey("shared-result-predicates-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledResult<int>(value => value == 5)
            .WithAction(_ => Task.FromResult(5));

        var stringStrategy = CreateStrategy()
            .WithCircuitKey("shared-result-predicates-key")
            .WithConsecutiveFailureThreshold(1)
            .WithAction(_ => Task.FromResult("healthy"));

        // Act & Assert
        (await typedStrategy.Execute<int>()).ShouldBe(5);
        (await stringStrategy.Execute<string>()).ShouldBe("healthy");
        (await typedStrategy.Execute<int>()).ShouldBe(5);
        (await stringStrategy.Execute<string>()).ShouldBe("healthy");
        (await typedStrategy.Execute<int>()).ShouldBe(5);
        (await typedStrategy.Execute<int>()).ShouldBe(5);

        await Should.ThrowAsync<CircuitBreakerOpenException>(typedStrategy.Execute<int>);
    }

    [Fact]
    public async Task Execute_WhenResultTypesShareCircuitKey_UsesFirstConfigurationForFailureThreshold()
    {
        // Arrange
        var stringStrategy = CreateStrategy()
            .WithCircuitKey("shared-result-type-configuration-key")
            .WithConsecutiveFailureThreshold(3)
            .WithHandledException<IOException>()
            .WithAction<string>(_ => throw new IOException("string failure"));

        var intStrategy = CreateStrategy()
            .WithCircuitKey("shared-result-type-configuration-key")
            .WithConsecutiveFailureThreshold(1)
            .WithHandledException<IOException>()
            .WithAction<int>(_ => throw new IOException("int failure"));

        // Act & Assert
        await Should.ThrowAsync<IOException>(stringStrategy.Execute<string>);
        await Should.ThrowAsync<IOException>(intStrategy.Execute<int>());
        await Should.ThrowAsync<IOException>(intStrategy.Execute<int>());
        await Should.ThrowAsync<CircuitBreakerOpenException>(stringStrategy.Execute<string>);
    }

    [Fact]
    public async Task Execute_WhenSharedCircuitTransitionsAcrossStrategies_UsesTriggeringCallbacksInQueueOrder()
    {
        // Arrange
        var notifications = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var openingCallbackStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOpeningCallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var initializer = CreateStrategy()
            .WithCircuitKey("per-transition-callbacks-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(1)
            .OnBreak((_, _) => notifications.Enqueue("initializer-opened"))
            .OnHalfOpen(() => notifications.Enqueue("initializer-half-opened"))
            .OnReset(() => notifications.Enqueue("initializer-closed"))
            .WithAction<string>(_ => Task.FromResult("initialized"));

        var openingStrategy = CreateStrategy()
            .WithCircuitKey("per-transition-callbacks-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(1)
            .OnBreak((_, _) =>
            {
                notifications.Enqueue("opening-started");
                openingCallbackStarted.SetResult(true);
                releaseOpeningCallback.Task.GetAwaiter().GetResult();
                notifications.Enqueue("opening-finished");
                throw new ApplicationException("notification callback failure");
            })
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => Task.FromException<int>(new HttpRequestException("downstream failure")));

        var recoveringStrategy = CreateStrategy()
            .WithCircuitKey("per-transition-callbacks-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(1)
            .OnHalfOpen(() => notifications.Enqueue("recovering-half-opened"))
            .OnReset(() =>
            {
                notifications.Enqueue("recovering-closed");
                recoveryClosed.SetResult(true);
            })
            .WithAction<string>(_ => Task.FromResult("recovered"));

        (await initializer.Execute<string>()).ShouldBe("initialized");

        // Act
        var openingCall = Task.Run(openingStrategy.Execute<int>);
        await openingCallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await Task.Delay(25, TestContext.Current.CancellationToken);

        (await recoveringStrategy.Execute<string>()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBe("recovered");

        notifications.ToArray().ShouldBe(OpeningStartedNotifications);

        releaseOpeningCallback.SetResult(true);

        await Should.ThrowAsync<HttpRequestException>(() => openingCall);
        await recoveryClosed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        notifications.ToArray().ShouldBe(QueuedTransitionNotifications);
    }

    [Fact]
    public async Task Execute_WhenTransitioningStrategyHasNoHandlers_DoesNotUseInitializerHandlers()
    {
        // Arrange
        var initializerBreaks = 0;
        var initializerHalfOpens = 0;
        var initializerResets = 0;

        var initializer = CreateStrategy()
            .WithCircuitKey("missing-transition-callbacks-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(1)
            .OnBreak((_, _) => initializerBreaks++)
            .OnHalfOpen(() => initializerHalfOpens++)
            .OnReset(() => initializerResets++)
            .WithAction<string>(_ => Task.FromResult("initialized"));

        var opener = CreateStrategy()
            .WithCircuitKey("missing-transition-callbacks-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(1)
            .WithHandledException<HttpRequestException>()
            .WithAction(_ => Task.FromException<int>(new HttpRequestException("failure")));

        var probe = CreateStrategy()
            .WithCircuitKey("missing-transition-callbacks-key")
            .WithConsecutiveFailureThreshold(1)
            .WithDurationOfBreak(1)
            .WithAction<string>(_ => Task.FromResult("recovered"));

        (await initializer.Execute<string>()).ShouldBe("initialized");

        // Act
        await Should.ThrowAsync<HttpRequestException>(opener.Execute<int>);
        await Task.Delay(25, TestContext.Current.CancellationToken);
        (await probe.Execute<string>()).ShouldBe("recovered");

        // Assert
        initializerBreaks.ShouldBe(0);
        initializerHalfOpens.ShouldBe(0);
        initializerResets.ShouldBe(0);
    }

    [Fact]
    public async Task Execute_WhenSharedCircuitHasConflictingConfiguration_ReportsConflictAndKeepsFirstThreshold()
    {
        // Arrange
        var first = CreateStrategy()
            .WithCircuitKey("configuration-conflict-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<HttpRequestException>()
            .WithAction<string>(_ => throw new HttpRequestException("failure"));

        var second = CreateStrategy()
            .WithCircuitKey("configuration-conflict-key")
            .WithConsecutiveFailureThreshold(1)
            .WithHandledException<HttpRequestException>()
            .WithAction<string>(_ => throw new HttpRequestException("failure"));

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(first.Execute<string>);
        await Should.ThrowAsync<HttpRequestException>(second.Execute<string>);
        await Should.ThrowAsync<CircuitBreakerOpenException>(second.Execute<string>);

        logger.ShouldHaveReceived(
            LogLevel.Warning,
            "Circuit breaker shared configuration differs from its initial configuration");
    }

    [Fact]
    public async Task Execute_WhenHandledExceptionPredicateHasSideEffects_ClassifiesOnlyOnce()
    {
        // Arrange
        var predicateCalls = 0;

        var strategy = CreateStrategy()
            .WithCircuitKey("single-classification-key")
            .WithConsecutiveFailureThreshold(5)
            .WithHandledException((_, _) =>
            {
                predicateCalls++;
                return true;
            })
            .WithAction<string>(_ => throw new HttpRequestException("action failure"))
            .WithFallback<string>(_ => Task.FromResult("fallback"));

        // Act
        var result = await strategy.Execute<string>();

        // Assert
        result.ShouldBe("fallback");
        predicateCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Execute_WhenActionThrowsBrokenCircuitException_PreservesActionException()
    {
        // Arrange
        var actionException = new Polly.CircuitBreaker.BrokenCircuitException("action failure");

        var strategy = CreateStrategy()
            .WithCircuitKey("action-broken-circuit-key")
            .WithConsecutiveFailureThreshold(2)
            .WithHandledException<Polly.CircuitBreaker.BrokenCircuitException>()
            .WithAction<string>(_ => throw actionException);

        // Act
        var thrown = await Should.ThrowAsync<Polly.CircuitBreaker.BrokenCircuitException>(strategy.Execute<string>);

        // Assert
        thrown.ShouldBeSameAs(actionException);
        thrown.StackTrace!.ShouldContain(
            nameof(Execute_WhenActionThrowsBrokenCircuitException_PreservesActionException));
    }

    [Fact]
    public async Task Execute_WhenAfterExecuteHookThrowsHandledException_DoesNotExecuteFallback()
    {
        // Arrange
        var fallbackCalled = false;

        var strategy = CreateStrategy()
            .WithCircuitKey("after-hook-isolation-key")
            .WithConsecutiveFailureThreshold(1)
            .WithHandledException<HttpRequestException>()
            .WithAction<string>(_ => Task.FromResult("action result"))
            .WithFallback<string>(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult("fallback");
            })
            .WithAfterExecute(() => Task.FromException(new HttpRequestException("after hook failure")));

        // Act & Assert
        await Should.ThrowAsync<HttpRequestException>(strategy.Execute<string>);
        fallbackCalled.ShouldBeFalse();
    }

    private CircuitBreakerStrategy<TestService> CreateStrategy()
    {
        var s = new CircuitBreakerStrategy<TestService>(pipelineRegistry);
        s.WithLogger(logger);
        s.WithCancellationToken(CancellationToken.None);
        s.WithActionDescription("TestAction");
        return s;
    }

    private sealed class TestStrategyPreConditionException : StrategyPreConditionException
    {
        public TestStrategyPreConditionException(string message)
            : base(message)
        {
        }
    }
}
