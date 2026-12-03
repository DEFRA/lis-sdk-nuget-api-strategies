// <copyright file="TestService.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Strategies.Tests.TestFramework.Services;

using System.Diagnostics.CodeAnalysis;

[ExcludeFromCodeCoverage]
public class TestService : ITestService
{
    public string Execute() => "Test";
}
