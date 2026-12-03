// <copyright file="CircuitBreakerPolicyFactory.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Strategies.Operations.Resilience.CircuitBreaker.Policies;

public class CircuitBreakerPolicyFactory : ICircuitBreakerPolicyFactory
{
    public ICircuitBreakerPolicy CreateHttpPolicy()
    {
        return new CircuitBreakerHttpPolicy();
    }
}
