// <copyright file="CircuitBreakerConfiguration.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;

internal sealed record CircuitBreakerConfiguration(
    int? ConsecutiveThreshold,
    double? FailureRatio,
    int? MinimumThroughput,
    TimeSpan? SamplingDuration,
    TimeSpan BreakDuration);
