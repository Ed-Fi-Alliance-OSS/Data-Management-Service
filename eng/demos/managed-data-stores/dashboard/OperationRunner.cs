// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.Demos.ManagedDataStores.Dashboard;

/// <summary>The state of the one operation that is running, or of the last one that ran.</summary>
internal sealed record OperationView(
    long Id,
    string Kind,
    string Title,
    string State,
    string StartedAt,
    string? FinishedAt,
    string? Phase,
    string? Error,
    string? Hint,
    bool StaleState,
    IReadOnlyList<string> Warnings
);

/// <summary>What a running operation uses to report what it is doing.</summary>
internal sealed class OperationContext(OperationRunner runner, ActivityFeed feed, string kind)
{
    public string Kind => kind;

    /// <summary>The step the operation is on. A description of what was requested, not of progress inside a service.</summary>
    public void Phase(string phase) => runner.Change(view => view with { Phase = phase });

    /// <summary>Something that did not stop the operation but that the presenter should know.</summary>
    public void Warn(string warning)
    {
        string safe = runner.Scrub(warning);
        runner.Change(view => view with { Warnings = [.. view.Warnings, safe] });
        Note($"Warning: {safe}", "main", "error");
    }

    public void Note(string text, string tone = "main", string kind = "note") =>
        feed.Add(
            new ActivityEntry
            {
                At = Clock.Now(),
                Kind = kind,
                Tone = tone,
                Operation = Kind,
                Text = text,
            }
        );
}

internal static class Clock
{
    public static string Now() => DateTimeOffset.UtcNow.ToString("O");
}

/// <summary>
/// Runs one demo operation at a time. A second request while one is running is refused, which is
/// what keeps a double click from creating two stores or deleting during a refresh.
/// </summary>
internal sealed class OperationRunner(ActivityFeed feed, Sanitizer sanitizer, CancellationToken stopping)
{
    private readonly Lock _gate = new();
    private OperationView? _current;
    private long _nextId;

    public OperationView? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>
    /// Starts the operation in the background, or returns null when another one is still running.
    /// </summary>
    public OperationView? TryStart(
        string kind,
        string title,
        Func<OperationContext, CancellationToken, Task> work
    )
    {
        OperationView started;
        lock (_gate)
        {
            if (_current is { State: "running" })
            {
                return null;
            }
            started = new OperationView(
                ++_nextId,
                kind,
                title,
                "running",
                Clock.Now(),
                null,
                null,
                null,
                null,
                false,
                []
            );
            _current = started;
        }

        OperationContext context = new(this, feed, kind);
        context.Note($"{title}: started", "support");
        _ = Task.Run(() => RunAsync(context, title, work), CancellationToken.None);
        return started;
    }

    /// <summary>Removes any credential from a text that is about to be shown.</summary>
    internal string Scrub(string text) => sanitizer.Text(text);

    internal void Change(Func<OperationView, OperationView> change)
    {
        lock (_gate)
        {
            if (_current is not null)
            {
                _current = change(_current);
            }
        }
    }

    private async Task RunAsync(
        OperationContext context,
        string title,
        Func<OperationContext, CancellationToken, Task> work
    )
    {
        try
        {
            await work(context, stopping);
            context.Note($"{title}: completed", "support");
            Change(view => view with { State = "completed", FinishedAt = Clock.Now(), Phase = null });
        }
        catch (DemoException e)
        {
            Fail(context, title, e.Message, e.Hint, e.StaleState);
        }
        catch (OperationCanceledException)
        {
            Fail(context, title, "The dashboard is shutting down; the operation was stopped.", null, false);
        }
#pragma warning disable CA1031 // The last line of defense: any failure must be reported, never lost.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Fail(
                context,
                title,
                $"Unexpected {e.GetType().Name}: {e.Message}",
                "This is a defect in the dashboard, not in the services. The demo state file was not changed by this failure.",
                false
            );
        }
    }

    private void Fail(OperationContext context, string title, string message, string? hint, bool stale)
    {
        // Messages can quote a service's own problem text, so they pass through the same scrubbing.
        string safeMessage = sanitizer.Text(message);
        string? safeHint = hint is null ? null : sanitizer.Text(hint);
        context.Note($"{title}: FAILED. {safeMessage}", "main", "error");
        Change(view =>
            view with
            {
                State = "failed",
                FinishedAt = Clock.Now(),
                Phase = null,
                Error = safeMessage,
                Hint = safeHint,
                StaleState = stale,
            }
        );
    }
}
