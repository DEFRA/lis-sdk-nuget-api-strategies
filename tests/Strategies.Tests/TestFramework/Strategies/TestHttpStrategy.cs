// <copyright file="TestHttpStrategy.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Strategies.Tests.TestFramework.Strategies;

using Defra.Livestock.Sdk.Strategies.Operations.Http.Base;
using Defra.Livestock.Sdk.Strategies.Tests.TestFramework.Services;

public sealed class TestHttpStrategy : HttpStrategyBase<TestService, TestHttpStrategy>
{
    public TestHttpStrategy()
    {
        SetParentBuilder(this);
    }

    public string? GetTargetDescription() => TargetDescription;

    public string? GetBaseUrl() => BaseUrl;

    public string? GetMediaType() => MediaType;

    public Dictionary<string, string> GetHeaders() => Headers;

    public int? GetTimeoutMs() => TimeoutMs;
}
