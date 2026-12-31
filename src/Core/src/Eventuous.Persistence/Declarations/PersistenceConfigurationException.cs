// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Thrown when persistence declarations are invalid or cannot be used.
/// </summary>
public class PersistenceConfigurationException : InvalidOperationException {
    internal PersistenceConfigurationException(string message, Exception? innerException = null) : base(message, innerException) => Issues = [message];

    internal PersistenceConfigurationException(IReadOnlyList<string> issues, Exception? innerException) : base(Describe(issues), innerException)
        => Issues = issues;

    /// <summary>
    /// Everything that is wrong, with at least one element. The message includes all of them.
    /// </summary>
    public IReadOnlyList<string> Issues { get; }

    static string Describe(IReadOnlyList<string> issues)
        => issues.Count == 1
            ? issues[0]
            : $"Persistence configuration has {issues.Count} issues:{string.Concat(issues.Select(x => $"{Environment.NewLine}- {x}"))}";
}

/// <summary>
/// Collects configuration issues, so they can all be reported at once
/// </summary>
sealed class PersistenceIssues {
    readonly List<string>    _messages   = [];
    readonly List<Exception> _exceptions = [];

    public bool Any => _messages.Count > 0;

    public void Add(string message, Exception? exception = null) {
        // Different rules can find the same issue
        if (_messages.Contains(message)) return;

        _messages.Add(message);
        if (exception != null) _exceptions.Add(exception);
    }

    public void AddRange(PersistenceIssues other) {
        foreach (var message in other._messages) Add(message);
        _exceptions.AddRange(other._exceptions);
    }

    public void ThrowIfAny() {
        if (!Any) return;

        throw new PersistenceConfigurationException(
            [.. _messages],
            _exceptions.Count switch {
                0 => null,
                1 => _exceptions[0],
                _ => new AggregateException(_exceptions),
            }
        );
    }
}
