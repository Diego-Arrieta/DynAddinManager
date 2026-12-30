using System.Diagnostics;
using DynAddinManager.Core.Models;
using DynAddinManager.DynamoIntegration;
using Xunit;

namespace DynAddinManager.Tests;

public sealed class DiagnosticTraceListenerTests
{
    [Fact]
    public void TraceListener_CapturesWriteAndWriteLine_AndInfersLevels()
    {
        var captured = new List<DiagnosticLogEntry>();
        using var listener = new DiagnosticTraceListener(captured.Add);

        Trace.Listeners.Add(listener);
        try
        {
            Trace.Write("Hello ");
            Trace.WriteLine("world");
            Trace.WriteLine("Warning: something looks odd");
            Trace.WriteLine("Error: boom");
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        Assert.Equal(3, captured.Count);
        Assert.Equal("Hello world", captured[0].Message);
        Assert.Equal(DiagnosticLevel.Info, captured[0].Level);
        Assert.Equal(DiagnosticLevel.Warning, captured[1].Level);
        Assert.Equal(DiagnosticLevel.Error, captured[2].Level);
    }
}
