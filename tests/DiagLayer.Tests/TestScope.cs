using System;
using DiagLayer;
using NUnit.Framework;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ClientOnlyAttribute : CategoryAttribute
{
    public ClientOnlyAttribute()
        : base("ClientOnly") { }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ServerOnlyAttribute : CategoryAttribute
{
    public ServerOnlyAttribute()
        : base("ServerOnly") { }
}

internal sealed class LogScope : IDisposable
{
    private readonly Action<string> previousInfo;
    private readonly Action<string> previousWarning;
    private readonly Action<string> previousError;

    private LogScope(Action<string>? info, Action<string>? warning, Action<string>? error)
    {
        previousInfo = DiagLog.Info;
        previousWarning = DiagLog.Warning;
        previousError = DiagLog.Error;

        if (info != null)
            DiagLog.Info = info;

        if (warning != null)
            DiagLog.Warning = warning;

        if (error != null)
            DiagLog.Error = error;
    }

    internal static LogScope Capture(
        Action<string>? info = null,
        Action<string>? warning = null,
        Action<string>? error = null
    ) => new(info, warning, error);

    public void Dispose()
    {
        DiagLog.Info = previousInfo;
        DiagLog.Warning = previousWarning;
        DiagLog.Error = previousError;
    }
}

internal sealed class ScopedOverride : IDisposable
{
    private readonly Action restore;

    private ScopedOverride(Action restore) => this.restore = restore;

    internal static ScopedOverride ServerAccess(DiagnosticReport.Access value)
    {
        DiagnosticReport.Access previous = DiagnosticReport.ServerAccess;
        DiagnosticReport.ServerAccess = value;
        return new ScopedOverride(() => DiagnosticReport.ServerAccess = previous);
    }

    internal static ScopedOverride ReportAccept(bool value)
    {
        bool previous = ReportUpload.Accept;
        ReportUpload.Accept = value;
        return new ScopedOverride(() => ReportUpload.Accept = previous);
    }

    public void Dispose() => restore();
}
