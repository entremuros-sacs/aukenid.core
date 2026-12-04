namespace Aukenid.Core.Engine;

using System;

/// <summary>
/// Runtime settings that affect prompts and model sampling. Deterministic mode is intended for
/// repeatable functional evaluations; the default keeps the current interactive behavior.
/// </summary>
public sealed class CoreRuntimeOptions
{
    private static readonly DateTimeOffset FixedReferenceTime =
        new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static CoreRuntimeOptions Interactive { get; } = new();

    public bool IsDeterministic { get; }

    public DateTimeOffset CurrentTime => IsDeterministic ? FixedReferenceTime : DateTimeOffset.Now;

    public CoreRuntimeOptions(bool isDeterministic = false)
    {
        IsDeterministic = isDeterministic;
    }
}
