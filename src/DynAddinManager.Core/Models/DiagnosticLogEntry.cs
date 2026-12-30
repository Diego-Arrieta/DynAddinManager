using System.Globalization;

namespace DynAddinManager.Core.Models;

/// <summary>Severity level for diagnostic log entries.</summary>
public enum DiagnosticLevel
{
    /// <summary>Informational event.</summary>
    Info,

    /// <summary>Non-fatal warning (for example Default ALC conflict or rooted ALC).</summary>
    Warning,

    /// <summary>Error that prevented a load, reload, or cache eviction step.</summary>
    Error
}

/// <summary>Structured entry displayed in the manager diagnostic console.</summary>
public sealed record DiagnosticLogEntry(
    DateTimeOffset Timestamp,
    DiagnosticLevel Level,
    string TargetName,
    string Message,
    string ExceptionDetail = "")
{
    /// <summary>Short single-line display string (timestamp, level, target, and message).</summary>
    public string DisplayLine
    {
        get
        {
            var time = Timestamp.LocalDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var targetPart = string.IsNullOrWhiteSpace(TargetName) ? string.Empty : $" [{TargetName}]";
            return $"{time} [{Level.ToString().ToUpperInvariant()}]{targetPart} {Message}";
        }
    }

    /// <summary>Formats the entry as a full readable line (including exception details) for clipboard export.</summary>
    public string FormatLine()
    {
        var line = DisplayLine;
        return string.IsNullOrWhiteSpace(ExceptionDetail) ? line : $"{line}{Environment.NewLine}{ExceptionDetail}";
    }
}
