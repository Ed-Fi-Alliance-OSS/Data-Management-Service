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
        var result = Observe(
            command =>
            {
                if (command.Connection == connection)
                {
                    commands.Add(command.CommandText);
                }
            },
            inspect
        );
        return (result, commands);
    }

    internal static T Observe<T>(Action<DbCommand> observe, Func<T> run)
    {
        var subscriptions = new List<IDisposable>();
        var listeners = DiagnosticListener.AllListeners.Subscribe(
            new Observer<DiagnosticListener>(listener =>
            {
                if (listener.Name == "SqlClientDiagnosticListener")
                {
                    subscriptions.Add(
                        listener.Subscribe(
                            new Observer<KeyValuePair<string, object?>>(item =>
                            {
                                if (item.Value is SqlClientCommandBefore before)
                                {
                                    observe(before.Command);
                                }
                            })
                        )
                    );
                }
            })
        );
        try
        {
            return run();
        }
        finally
        {
            listeners.Dispose();
            foreach (var subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
