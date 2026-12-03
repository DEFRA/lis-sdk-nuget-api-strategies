// <copyright file="TestRequest.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Strategies.Tests.TestFramework.Data;

using Defra.Livestock.Sdk.Strategies.Requests;

public class TestRequest : ILoggableById
{
    public string Id { get; init; } = "123";

    public string GetLoggableId() => Id;
}
