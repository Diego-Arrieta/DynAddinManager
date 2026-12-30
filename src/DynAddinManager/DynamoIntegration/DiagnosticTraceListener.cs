using System.Diagnostics;
using DynAddinManager.Core.Models;

namespace DynAddinManager.DynamoIntegration;

/// <summary>
/// Captures <see cref="Trace"/> and <see cref="Debug"/> output emitted by user add-ins
/// and forwards it into DynAddinManager's diagnostic log stream.
/// </summary>
public sealed class DiagnosticTraceListener : TraceListener
{
    private readonly Action<DiagnosticLogEntry> _onEntry;
    private readonly object _bufferGate = new();
    private readonly System.Text.StringBuilder _pending = new();
    [ThreadStatic]
    private static bool _isDispatching;

    /// <summary>Creates a listener forwarding entries to <paramref name="onEntry"/>.</summary>
    public DiagnosticTraceListener(Action<DiagnosticLogEntry> onEntry)
        : base("DynAddinManagerTraceListener")
    {
        _onEntry = onEntry ?? throw new ArgumentNullException(nameof(onEntry));
    }

    /// <inheritdoc />
    public override void Write(string? message)
    {
        if (string.IsNullOrEmpty(message) || _isDispatching)
        {
            return;
        }

        lock (_bufferGate)
        {
            _pending.Append(message);
        }
    }

    /// <inheritdoc />
    public override void WriteLine(string? message)
    {
        if (_isDispatching)
        {
            return;
        }

        string combined;
        lock (_bufferGate)
        {
            if (_pending.Length > 0)
            {
                _pending.Append(message);
                combined = _pending.ToString();
                _pending.Clear();
            }
            else
            {
                combined = message ?? string.Empty;
            }
        }

        if (string.IsNullOrWhiteSpace(combined))
        {
            return;
        }

        try
        {
            _isDispatching = true;
            _onEntry(new DiagnosticLogEntry(
                DateTimeOffset.UtcNow,
                InferLevel(combined),
                "Trace",
                combined.TrimEnd()));
        }
        finally
        {
            _isDispatching = false;
        }
    }

    /// <inheritdoc />
    public override void Flush()
    {
        if (_isDispatching)
        {
            return;
        }

        string? leftover = null;
        lock (_bufferGate)
        {
            if (_pending.Length > 0)
            {
                leftover = _pending.ToString();
                _pending.Clear();
            }
        }

        if (!string.IsNullOrWhiteSpace(leftover))
        {
            try
            {
                _isDispatching = true;
                _onEntry(new DiagnosticLogEntry(
                    DateTimeOffset.UtcNow,
                    InferLevel(leftover),
                    "Trace",
                    leftover.TrimEnd()));
            }
            finally
            {
                _isDispatching = false;
            }
        }
    }

    private static DiagnosticLevel InferLevel(string text)
    {
        if (text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("exception", StringComparison.OrdinalIgnoreCase))
        {
            return DiagnosticLevel.Error;
        }

        if (text.Contains("warn", StringComparison.OrdinalIgnoreCase))
        {
            return DiagnosticLevel.Warning;
        }

        return DiagnosticLevel.Info;
    }
}
