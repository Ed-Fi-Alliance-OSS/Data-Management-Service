// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
public class Given_a_cancellation_timer_reset
{
    private const string Reset = "CancellationTokenSource.CancelAfter";
    private const string Imports = """
        #nullable enable
        using System;
        using System.Threading;
        using Microsoft.Extensions.Time.Testing;
        using Source = System.Threading.CancellationTokenSource;

        """;

    [Test]
    public async Task It_checks_the_bound_reset_duration_independently_of_construction()
    {
        const string Code = """
            class Worker
            {
                void Start(int milliseconds, TimeSpan delay, CancellationToken caller)
                {
                    new Source().CancelAfter(millisecondsDelay: 0);
                    new Source(15).CancelAfter(10);
                    Source.CreateLinkedTokenSource(caller).CancelAfter(delay: delay);
                    using Source first = new(Timeout.InfiniteTimeSpan);
                    first.CancelAfter(milliseconds);
                    using var second = new Source(Timeout.Infinite);
                    second.CancelAfter(delay + TimeSpan.FromTicks(1));
                    using var third = new Source(5);
                    third.CancelAfter(Timeout.InfiniteTimeSpan);
                    third.CancelAfter(millisecondsDelay: 1 - 2);
                    third.CancelAfter(TimeSpan.FromMilliseconds(-1));
                    using Source both = new(delay);
                    both.CancelAfter(TimeSpan.Zero);
                }
            }
            """;

        await VerifyAsync(
            Code,
            ("EDFI1001", Reset, "new Source().CancelAfter(millisecondsDelay: 0)"),
            ("EDFI1001", "CancellationTokenSource", "new Source(15)"),
            ("EDFI1001", Reset, "new Source(15).CancelAfter(10)"),
            ("EDFI1001", Reset, "Source.CreateLinkedTokenSource(caller).CancelAfter(delay: delay)"),
            ("EDFI1001", Reset, "first.CancelAfter(milliseconds)"),
            ("EDFI1001", Reset, "second.CancelAfter(delay + TimeSpan.FromTicks(1))"),
            ("EDFI1001", "CancellationTokenSource", "new Source(5)"),
            ("EDFI1001", "CancellationTokenSource", "new(delay)"),
            ("EDFI1001", Reset, "both.CancelAfter(TimeSpan.Zero)")
        );
    }

    [Test]
    public async Task It_follows_identity_casts_on_the_source_and_its_definition()
    {
        const string Code = """
            class Worker
            {
                void Start(TimeProvider clock, CancellationToken token)
                {
                    using var source = new Source();
                    ((Source)source).CancelAfter(1);
                    using var linked = (Source)Source.CreateLinkedTokenSource(token);
                    linked.CancelAfter(2);
                    Source? pending = null;
                    ((Source?)(pending ??= (Source)new Source()))?.CancelAfter(3);
                    using var real = (Source)new Source(Timeout.InfiniteTimeSpan, TimeProvider.System);
                    ((Source)real).CancelAfter(4);
                    using var controlled = (Source)new Source(Timeout.InfiniteTimeSpan, clock);
                    ((Source)controlled).CancelAfter(5);
                }
            }
            """;

        await VerifyAsync(
            Code,
            ("EDFI1002", Reset, "((Source)source).CancelAfter(1)"),
            ("EDFI1002", Reset, "linked.CancelAfter(2)"),
            ("EDFI1002", Reset, "((Source?)(pending ??= (Source)new Source()))?.CancelAfter(3)"),
            ("EDFI1001", Reset, "((Source)real).CancelAfter(4)")
        );
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_skips_resets_with_an_unchanged_infinite_duration_local(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    using var source = new Source();
                    var forever = Timeout.InfiniteTimeSpan;
                    source.CancelAfter(forever);
                    var changed = Timeout.InfiniteTimeSpan;
                    changed = TimeSpan.Zero;
                    source.CancelAfter(changed);
                    var escaped = Timeout.InfiniteTimeSpan;
                    Update(ref escaped);
                    source.CancelAfter(escaped);
                }

                static void Update(ref TimeSpan duration) => duration = TimeSpan.Zero;
            }
            """;

        await VerifyAsync(
            code,
            (id, Reset, "source.CancelAfter(changed)"),
            (id, Reset, "source.CancelAfter(escaped)")
        );
    }

    [Test]
    public async Task It_checks_the_clock_visible_at_the_reset_even_when_construction_has_none()
    {
        const string Code = """
            class Worker
            {
                void Start(CancellationToken caller)
                {
                    using var deadline = new Source(1);
                    Action<TimeProvider> renew = clock => deadline.CancelAfter(2);
                    Source? linked = null;
                    linked?.CancelAfter(0);
                    linked = Source.CreateLinkedTokenSource(caller);
                    Action reset = () => linked.CancelAfter(3);
                    linked?.CancelAfter(4);
                }
            }
            """;

        await VerifyAsync(
            Code,
            ("EDFI1001", "CancellationTokenSource", "new Source(1)"),
            ("EDFI1002", Reset, "deadline.CancelAfter(2)"),
            ("EDFI1001", Reset, "linked.CancelAfter(3)"),
            ("EDFI1001", Reset, "linked?.CancelAfter(4)")
        );
    }

    [Test]
    public async Task It_reports_only_the_clock_bypass_on_implicit_resets_including_a_link_to_a_fake_deadline()
    {
        const string Code = """
            class Worker
            {
                void Start(TimeProvider clock, CancellationToken caller, TimeSpan delay)
                {
                    using var controlled = new Source(delay, new FakeTimeProvider());
                    using var linked = Source.CreateLinkedTokenSource(caller, controlled.Token);
                    linked.CancelAfter(delay);
                    Source? pending = null;
                    try
                    {
                        pending = Source.CreateLinkedTokenSource(caller);
                        pending.CancelAfter(0);
                    }
                    finally { pending?.Dispose(); }
                    Source ordinary;
                    ordinary = new();
                    ordinary.CancelAfter(millisecondsDelay: 1);
                    using Source timed = new(delay);
                    timed.CancelAfter(delay: TimeSpan.Zero);
                    timed.CancelAfter(Timeout.Infinite);
                }
            }
            """;

        await VerifyAsync(
            Code,
            ("EDFI1002", Reset, "linked.CancelAfter(delay)"),
            ("EDFI1002", Reset, "pending.CancelAfter(0)"),
            ("EDFI1002", Reset, "ordinary.CancelAfter(millisecondsDelay: 1)"),
            ("EDFI1002", "CancellationTokenSource", "new(delay)"),
            ("EDFI1002", Reset, "timed.CancelAfter(delay: TimeSpan.Zero)")
        );
    }

    [Test]
    public async Task It_uses_the_original_explicit_provider_even_after_infinite_construction()
    {
        const string Code = """
            sealed class OffsetClock : TimeProvider { }
            class Worker
            {
                void Start(TimeProvider? optional, FakeTimeProvider fake)
                {
                    var system = TimeProvider.System;
                    Source? real = null;
                    real = new(timeProvider: system, delay: Timeout.InfiniteTimeSpan);
                    real.CancelAfter(1);
                    new Source(Timeout.InfiniteTimeSpan, new OffsetClock()).CancelAfter(2);
                    using var controlled = new Source(Timeout.InfiniteTimeSpan, fake);
                    controlled.CancelAfter(3);
                    using Source unknown = new(Timeout.InfiniteTimeSpan, optional ?? TimeProvider.System);
                    unknown.CancelAfter(4);
                    Source? deferred = null;
                    deferred ??= new(Timeout.InfiniteTimeSpan, fake);
                    deferred.CancelAfter(5);
                    Source? fallback = null;
                    fallback ??= new(Timeout.InfiniteTimeSpan, system);
                    fallback.CancelAfter(6);
                }
            }
            """;

        await VerifyAsync(
            Code,
            ("EDFI1001", Reset, "real.CancelAfter(1)"),
            ("EDFI1001", Reset, "new Source(Timeout.InfiniteTimeSpan, new OffsetClock()).CancelAfter(2)"),
            ("EDFI1001", Reset, "fallback.CancelAfter(6)")
        );
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_follows_the_only_assignment_before_a_local_function_runs(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source source;
                    void Reset() => source.CancelAfter(1);
                    source = new();
                    Reset();
                }
            }
            """;

        await VerifyAsync(code, (id, Reset, "source.CancelAfter(1)"));
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_nullable_sources_captured_before_their_only_assignment(
        string parameter,
        string id
    )
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source? source = null;
                    void Reset() => source?.CancelAfter(1);
                    source = new();
                    Reset();

                    Source? pending = null;
                    Action reset = () => pending?.CancelAfter(2);
                    pending ??= new();
                    reset();

                    Source? controlled = null;
                    Action renew = () => controlled?.CancelAfter(3);
                    controlled = new(Timeout.InfiniteTimeSpan, new FakeTimeProvider());
                    renew();

                    Source? early = null;
                    void Initialize()
                    {
                        early?.CancelAfter(4);
                        early = new();
                    }
                    Initialize();
                }
            }
            """;

        await VerifyAsync(
            code,
            (id, Reset, "source?.CancelAfter(1)"),
            (id, Reset, "pending?.CancelAfter(2)")
        );
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_only_resets_after_a_null_coalescing_assignment(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source? source = null;
                    source?.CancelAfter(0);
                    source ??= new();
                    source.CancelAfter(1);
                }
            }
            """;

        await VerifyAsync(code, (id, Reset, "source.CancelAfter(1)"));
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_the_source_retained_from_the_previous_iteration(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    CancellationTokenSource? source = null;
                    Source? guarded = null, inline = null, nested = null;
                    for (int i = 0; i < 2; i++)
                    {
                        source?.CancelAfter(1);
                        source ??= new();
                        guarded?.CancelAfter(1);
                        if (guarded is null) { guarded = new(); }
                        inline?.CancelAfter(1);
                        if (inline is null) inline = new();
                        nested?.CancelAfter(1);
                        { nested ??= new(); }
                    }
                }
            }
            """;

        await VerifyAsync(
            code,
            (id, Reset, "source?.CancelAfter(1)"),
            (id, Reset, "guarded?.CancelAfter(1)"),
            (id, Reset, "inline?.CancelAfter(1)"),
            (id, Reset, "nested?.CancelAfter(1)")
        );
    }

    [TestCase("", "EDFI1001")]
    [TestCase(", TimeProvider clock", "EDFI1002")]
    public async Task It_checks_a_retained_source_inside_a_repeating_guard(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start(bool enabled{{parameter}})
                {
                    Source? retained = null, once = null;
                    for (int i = 0; i < 2; i++)
                    {
                        if (enabled)
                        {
                            retained?.CancelAfter(1);
                            retained ??= new();
                        }
                        if (i == 0)
                        {
                            once?.CancelAfter(2);
                            once ??= new();
                        }
                    }
                }
            }
            """;

        await VerifyAsync(code, (id, Reset, "retained?.CancelAfter(1)"));
    }

    [TestCase("", "EDFI1001")]
    [TestCase(", TimeProvider clock", "EDFI1002")]
    public async Task It_respects_exits_from_nested_blocks_up_to_the_loop_boundary(
        string parameter,
        string id
    )
    {
        var code = $$"""
            class Worker
            {
                void Start(bool create{{parameter}})
                {
                    Source? exited = null, retained = null;
                    { if (create) { exited = new(); return; } }
                    exited?.CancelAfter(1);

                    while (true)
                    {
                        if (!create) { retained = new(); break; }
                        break;
                    }
                    retained?.CancelAfter(2);
                }
            }
            """;

        await VerifyAsync(code, (id, Reset, "retained?.CancelAfter(2)"));
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_a_source_initialized_in_the_else_arm_on_the_previous_pass(
        string parameter,
        string id
    )
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    CancellationTokenSource? source = null;
                    for (int i = 0; i < 2; i++)
                    {
                        if (source is not null)
                            source.CancelAfter(1);
                        else
                            source = new();
                    }
                }
            }
            """;

        await VerifyAsync(code, (id, Reset, "source.CancelAfter(1)"));
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_resets_before_either_orientation_of_a_two_arm_guard(
        string parameter,
        string id
    )
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source? source = null, inverted = null;
                    while (true)
                    {
                        source?.CancelAfter(1);
                        if (source is null) source = new();
                        else break;
                    }
                    while (true)
                    {
                        inverted?.CancelAfter(2);
                        if (inverted is not null) { break; }
                        else { inverted = new(); }
                    }
                }
            }
            """;

        await VerifyAsync(
            code,
            (id, Reset, "source?.CancelAfter(1)"),
            (id, Reset, "inverted?.CancelAfter(2)")
        );
    }

    [TestCase("", "EDFI1001")]
    [TestCase(", TimeProvider clock", "EDFI1002")]
    public async Task It_requires_another_pass_to_reach_the_opposite_arm(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start(bool choose{{parameter}})
                {
                    Source? once = null, guarded = null, retained = null, pattern = null, bare = null;
                    if (choose) once = new();
                    else once?.CancelAfter(1);
                    if (guarded is null) { guarded = new(); }
                    else { guarded.CancelAfter(2); }

                    for (int i = 0; i < 2; i++)
                    {
                        if (i == 0) retained = new();
                        else retained?.CancelAfter(3);
                        if (i is 0) pattern = new();
                        else pattern?.CancelAfter(3);
                        Source? fresh = null;
                        if (fresh is null) fresh = new();
                        else fresh.CancelAfter(4);
                    }
                    for (int i = 0; i < 2; i++)
                        if (bare is not null) bare.CancelAfter(5);
                        else bare = new();
                }
            }
            """;

        await VerifyAsync(
            code,
            (id, Reset, "retained?.CancelAfter(3)"),
            (id, Reset, "pattern?.CancelAfter(3)"),
            (id, Reset, "bare.CancelAfter(5)")
        );
    }

    [TestCase("")]
    [TestCase("TimeProvider clock")]
    public async Task It_skips_resets_when_only_the_other_arm_can_repeat(string parameter)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source? stopped = null, skipped = null, returned = null;
                    while (true)
                    {
                        if (stopped is null) { stopped = new(); break; }
                        else stopped.CancelAfter(1);
                    }
                    while (true)
                    {
                        skipped?.CancelAfter(2);
                        if (skipped is null) skipped = new();
                        else { skipped.CancelAfter(3); continue; }
                        break;
                    }
                    while (true)
                    {
                        if (returned is not null) returned.CancelAfter(4);
                        else { returned = new(); return; }
                    }
                }
            }
            """;

        await VerifyAsync(code);
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_a_retained_source_read_after_its_guarded_assignment(
        string parameter,
        string id
    )
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source? source = null;
                    for (int i = 0; i < 2; i++)
                    {
                        source?.CancelAfter(1);
                        if (source is null)
                        {
                            source = new();
                            _ = source.Token;
                        }
                    }
                }
            }
            """;

        await VerifyAsync(code, (id, Reset, "source?.CancelAfter(1)"));
    }

    [Test]
    public async Task It_skips_loop_assignments_that_cannot_initialize_the_source()
    {
        const string Code = """
            class Worker
            {
                void Start()
                {
                    Source? inverted = null, unrelated = null, deferred = null, guarded = null;
                    Source? wrongArm = null, wrongGuard = null;
                    using var other = new Source();
                    for (int i = 0; i < 2; i++)
                    {
                        inverted?.CancelAfter(1);
                        if (inverted is not null) inverted = new();
                        unrelated?.CancelAfter(1);
                        if (other is null) unrelated = new();
                        deferred?.CancelAfter(1);
                        void Initialize() { if (deferred is null) deferred = new(); }
                        if (guarded is null)
                        {
                            guarded?.CancelAfter(1);
                            guarded = new();
                        }
                        if (wrongArm is null) wrongArm?.CancelAfter(1);
                        else wrongArm = new();
                        if (other is not null) wrongGuard?.CancelAfter(1);
                        else wrongGuard = new();
                    }
                }
            }
            """;

        await VerifyAsync(Code);
    }

    [Test]
    public async Task It_follows_a_continue_only_when_it_can_carry_the_assignment_to_the_reset()
    {
        const string Code = """
            class Worker
            {
                void Start(bool repeat)
                {
                    Source? retained = null;
                    Source? skipped = null;
                    for (int i = 0; i < 2; i++)
                    {
                        retained?.CancelAfter(TimeSpan.Zero);
                        skipped?.CancelAfter(TimeSpan.Zero);
                        retained = new();
                        if (repeat) continue;
                        skipped = new();
                        if (false) continue;
                        break;
                    }

                    Source? singlePass = null;
                    do
                    {
                        singlePass?.CancelAfter(1);
                        singlePass ??= new();
                        continue;
                    } while (false);
                }
            }
            """;

        await VerifyAsync(Code, ("EDFI1001", Reset, "retained?.CancelAfter(TimeSpan.Zero)"));
    }

    [TestCase("")]
    [TestCase("TimeProvider clock")]
    public async Task It_skips_loop_resets_without_a_known_finite_system_timer(string parameter)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source? once = null;
                    for (int i = 0; i < 2; i++)
                    {
                        once?.CancelAfter(1);
                        once ??= new();
                        break;
                    }
                    once?.Dispose();

                    Source? controlled = null;
                    Source? infinite = null;
                    Source? unreachable = null;
                    Source? changed = null;
                    Source? escaped = null;
                    for (int i = 0; i < 2; i++)
                    {
                        Source? fresh = null;
                        fresh?.CancelAfter(2);
                        fresh ??= new();
                        controlled?.CancelAfter(3);
                        controlled ??= new(Timeout.InfiniteTimeSpan, new FakeTimeProvider());
                        infinite?.CancelAfter(Timeout.Infinite);
                        infinite ??= new();
                        if (false) unreachable?.CancelAfter(4);
                        unreachable ??= new();
                        changed?.CancelAfter(5);
                        changed ??= new();
                        escaped?.CancelAfter(6);
                        escaped ??= new();
                    }
                    changed = new();
                    ref var alias = ref escaped;
                }
            }
            """;

        await VerifyAsync(code);
    }

    [TestCase("", "EDFI1001")]
    [TestCase("TimeProvider clock", "EDFI1002")]
    public async Task It_checks_the_result_of_a_single_assignment_at_the_reset(string parameter, string id)
    {
        var code = $$"""
            class Worker
            {
                void Start({{parameter}})
                {
                    Source first;
                    (first = new Source()).CancelAfter(1);
                    Source? pending = null;
                    pending?.CancelAfter(0);
                    (pending ??= new()).CancelAfter(2);
                    pending.CancelAfter(3);
                    Source? linked = null;
                    (linked = Source.CreateLinkedTokenSource(CancellationToken.None))?.CancelAfter(4);
                }
            }
            """;

        await VerifyAsync(
            code,
            (id, Reset, "(first = new Source()).CancelAfter(1)"),
            (id, Reset, "(pending ??= new()).CancelAfter(2)"),
            (id, Reset, "pending.CancelAfter(3)"),
            (id, Reset, "(linked = Source.CreateLinkedTokenSource(CancellationToken.None))?.CancelAfter(4)")
        );
    }

    [Test]
    public async Task It_preserves_the_assigned_provider_and_skips_ambiguous_assignment_receivers()
    {
        const string Code = """
            class Worker
            {
                void Start(FakeTimeProvider fake, Source? supplied)
                {
                    Source? real = null;
                    (real ??= new(Timeout.InfiniteTimeSpan, TimeProvider.System)).CancelAfter(1);
                    Source controlled;
                    (controlled = new(Timeout.InfiniteTimeSpan, fake)).CancelAfter(2);
                    Source? deferred = null;
                    (deferred ??= new(Timeout.InfiniteTimeSpan, fake)).CancelAfter(3);
                    Source? unknown = supplied;
                    (unknown ??= new()).CancelAfter(4);
                    Source? changed = null;
                    (changed ??= new()).CancelAfter(5);
                    changed = new(Timeout.InfiniteTimeSpan, fake);
                    Source escaped;
                    (escaped = new()).CancelAfter(6);
                    ref var alias = ref escaped;
                }
            }
            """;

        await VerifyAsync(
            Code,
            (
                "EDFI1001",
                Reset,
                "(real ??= new(Timeout.InfiniteTimeSpan, TimeProvider.System)).CancelAfter(1)"
            )
        );
    }

    [Test]
    public async Task It_preserves_the_provider_of_an_unchanged_deadline_captured_by_a_callback()
    {
        const string Code = """
            class Worker(TimeProvider clock)
            {
                void Run(Action<CancellationToken, Action> call, CancellationToken caller, TimeSpan delay)
                {
                    using Source injected = new(delay, clock);
                    using var linked = Source.CreateLinkedTokenSource(caller, injected.Token);
                    call(linked.Token, () => injected.CancelAfter(delay));
                    call(linked.Token, () => linked.CancelAfter(delay));
                    using Source real = new(delay, TimeProvider.System);
                    call(caller, () => real.CancelAfter(5));
                    Source ordinary = new();
                    void Reset() => ordinary.CancelAfter(6);
                    call(caller, Reset);
                }
            }
            """;

        await VerifyAsync(
            Code,
            ("EDFI1002", Reset, "linked.CancelAfter(delay)"),
            ("EDFI1001", "CancellationTokenSource", "new(delay, TimeProvider.System)"),
            ("EDFI1001", Reset, "real.CancelAfter(5)"),
            ("EDFI1002", Reset, "ordinary.CancelAfter(6)")
        );
    }

    [Test]
    public async Task It_skips_conflicting_writes_mixed_origins_and_ref_escapes()
    {
        const string Code = """
            class Worker
            {
                void Replace(ref Source source) { }
                void Start(TimeProvider clock, bool choose)
                {
                    var changed = new Source();
                    changed = new Source(Timeout.InfiniteTimeSpan, clock);
                    changed.CancelAfter(1);
                    Source? branches = null;
                    if (choose) branches = new();
                    else branches = Source.CreateLinkedTokenSource(CancellationToken.None);
                    branches.CancelAfter(2);
                    var mixed = choose ? new Source() : new Source(Timeout.InfiniteTimeSpan, clock);
                    mixed.CancelAfter(3);
                    Source captured = new();
                    Action reset = () => captured.CancelAfter(4);
                    captured = new();
                    reset();
                    var overwritten = new Source();
                    Action write = () => overwritten = new();
                    overwritten.CancelAfter(5);
                    Source? escaped = null;
                    escaped = new();
                    Replace(ref escaped);
                    escaped.CancelAfter(6);
                    var indirect = new Source();
                    ref var alias = ref indirect;
                    indirect.CancelAfter(7);
                    alias.CancelAfter(8);
                    var pair = new Source();
                    (pair, _) = (new Source(), 0);
                    pair.CancelAfter(9);
                    Source? coalesced = new();
                    coalesced ??= new();
                    coalesced.CancelAfter(10);
                    var replaced = new Source();
                    void Set(out Source value) => value = new();
                    Set(out replaced);
                    replaced.CancelAfter(11);
                    Source? nullable = new();
                    Replace(ref nullable!);
                    nullable.CancelAfter(12);
                    Source? reassigned = null;
                    reassigned ??= new();
                    reassigned.CancelAfter(13);
                    reassigned = new();
                    Source? byRef = null;
                    byRef ??= new();
                    Replace(ref byRef);
                    byRef.CancelAfter(14);
                }
            }
            """;

        await VerifyAsync(Code);
    }

    [Test]
    public async Task It_skips_unresolved_receivers_and_unrelated_symbols()
    {
        const string Code = """
            class Other
            {
                public static Source CreateLinkedTokenSource(CancellationToken token) => new();
                public void CancelAfter(int millisecondsDelay) { }
            }
            class Worker
            {
                Source field = new();
                void Start(Source supplied, TimeProvider clock)
                {
                    field.CancelAfter(1);
                    supplied.CancelAfter(2);
                    var unknown = Other.CreateLinkedTokenSource(supplied.Token);
                    unknown.CancelAfter(3);
                    new Other().CancelAfter(4);
                }
            }
            """;

        await VerifyAsync(Code);
    }

    private static async Task VerifyAsync(
        string code,
        params (string Id, string Operation, string Expression)[] expected
    )
    {
        await TimingAnalyzerTest.VerifyAsync("Worker.Tests.Unit", Imports + code, expected);
        await TimingAnalyzerTest.VerifyAsync(
            "Worker",
            Imports + code,
            expected.Where(e => e.Id == "EDFI1002").ToArray()
        );
    }
}
