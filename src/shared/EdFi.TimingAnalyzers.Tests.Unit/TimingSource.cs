// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

internal sealed class TimingSource
{
    private readonly StringBuilder _source = new();

    public TextSpan Append(string text)
    {
        int start = _source.Length;
        _source.Append(text);
        return new TextSpan(start, text.Length);
    }

    // A null ID marks an operation that must stay silent in this project.
    public async Task VerifyAsync(
        string projectName,
        params (string? Id, string Operation, TextSpan Span)[] operations
    )
    {
        string source = _source.ToString();
        var expected = operations.Where(o => o.Id is not null).Select(o => (o.Id!, o.Operation, o.Span));
        try
        {
            await TimingAnalyzerTest.VerifyAsync(projectName, source, expected);
        }
        catch (Exception error)
        {
            throw new AssertionException($"Project {projectName}\n{source}\n{error.Message}", error);
        }
    }
}
