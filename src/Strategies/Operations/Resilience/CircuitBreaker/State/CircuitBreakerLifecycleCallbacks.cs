// <copyright file="CircuitBreakerLifecycleCallbacks.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;

internal sealed record CircuitBreakerLifecycleCallbacks(
    Action<string, Exception?, TimeSpan>? OnOpened = null,
    Action<string>? OnClosed = null,
    Action<string>? OnHalfOpened = null,
    Action? OnCallbackFailure = null,
    Action? OnSaturated = null)
{
    public static CircuitBreakerLifecycleCallbacks Empty { get; } = new();
}
