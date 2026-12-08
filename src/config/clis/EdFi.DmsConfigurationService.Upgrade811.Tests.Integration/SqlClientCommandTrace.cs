// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient.Diagnostics;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal static class SqlClientCommandTrace
{
    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);

        public void OnCompleted() { }

        public void OnError(Exception error) => throw error;
    }

    internal static (T Result, List<string> Commands) Capture<T>(DbConnection connection, Func<T> inspect)
    {
        var commands = new List<string>();
        IDisposable? events = null;
        using var listeners = DiagnosticListener.AllListeners.Subscribe(
            new Observer<DiagnosticListener>(listener =>
            {
                if (listener.Name == "SqlClientDiagnosticListener")
                {
                    events = listener.Subscribe(
                        new Observer<KeyValuePair<string, object?>>(item =>
                        {
                            if (
                                item.Value is SqlClientCommandBefore before
                                && before.Command.Connection == connection
                            )
                            {
                                commands.Add(before.Command.CommandText);
                            }
                        })
                    );
                }
            })
        );
        try
        {
            return (inspect(), commands);
        }
        finally
        {
            events?.Dispose();
        }
    }
}
