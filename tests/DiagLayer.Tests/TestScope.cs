using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using DiagLayer;
using HarmonyLib;
using NUnit.Framework;
using UnityEngine;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ClientOnlyAttribute : CategoryAttribute
{
    public ClientOnlyAttribute()
        : base("ClientOnly") { }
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

    internal static ScopedOverride ReportSend(bool value)
    {
        bool previous = ReportUpload.Send;
        ReportUpload.Send = value;
        return new ScopedOverride(() => ReportUpload.Send = previous);
    }

    internal static ScopedOverride Logs(
        Action<string>? info = null,
        Action<string>? warning = null,
        Action<string>? error = null
    )
    {
        (Action<string> Info, Action<string> Warning, Action<string> Error) previous = (
            DiagLog.Info,
            DiagLog.Warning,
            DiagLog.Error
        );
        DiagLog.Info = info ?? previous.Info;
        DiagLog.Warning = warning ?? previous.Warning;
        DiagLog.Error = error ?? previous.Error;
        return new ScopedOverride(() => (DiagLog.Info, DiagLog.Warning, DiagLog.Error) = previous);
    }

    public void Dispose() => restore();
}

internal static class Fakes
{
    // One counter for every fixture. The game keeps ZDO owners in statics keyed by ZDOID and never clears them
    private static uint id;

    internal static uint NextId() => ++id;

    internal static T Fake<T>()
        where T : UnityEngine.Object
    {
        var value = (T)FormatterServices.GetUninitializedObject(typeof(T));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(value, new IntPtr(NextId()));
        return value;
    }

    internal static ZNetPeer Peer(long uid, string name)
    {
        var peer = (ZNetPeer)FormatterServices.GetUninitializedObject(typeof(ZNetPeer));
        peer.m_uid = uid;
        peer.m_playerName = name;
        peer.m_rpc = (ZRpc)FormatterServices.GetUninitializedObject(typeof(ZRpc));
        peer.m_socket = (ZSteamSocket)FormatterServices.GetUninitializedObject(typeof(ZSteamSocket));
        return peer;
    }

    internal static ItemDrop.ItemData Item(string name, int amount) =>
        new ItemDrop.ItemData
        {
            m_shared = new ItemDrop.ItemData.SharedData
            {
                m_name = name,
                m_maxStackSize = 50,
                m_maxQuality = 3,
            },
            m_stack = amount,
            m_quality = 1,
            m_gridPos = new Vector2i(0, 0),
        };

    internal static void Hook(Harmony harmony, Type type, string method, Delegate prefix, Type[]? arguments = null) =>
        harmony.Patch(AccessTools.Method(type, method, arguments), prefix: new HarmonyMethod(prefix.Method));

    internal static object? Call(Type type, string method, params object?[] arguments) =>
        AccessTools.Method(type, method).Invoke(null, arguments);

    internal static string Sandbox(string prefix) =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox", prefix + "-" + Guid.NewGuid().ToString("N"));

    internal static string Logs(string directory) =>
        string.Join("", Directory.GetFiles(directory, "*.tsv").Select(ReadLog));

    private static string ReadLog(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    internal static void ResetDiagnostics()
    {
        CompatBridge.Detach();
        DiagnosticsPatch.Reset();
        ContainerTracker.Reset();
        ChestDiagnostics.Disable();
    }

    internal static bool OperatingSystem(ref string __result)
    {
        __result = "fixture";
        return false;
    }

    internal static bool Transform(ref Transform __result)
    {
        __result = Fake<Transform>();
        return false;
    }
}
