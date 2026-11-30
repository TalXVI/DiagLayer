using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using HarmonyLib;
using NUnitLite;
using SysConsole = System.Console;

internal static class Program
{
    internal static readonly string Profile =
        Environment.GetEnvironmentVariable("PROFILE_PATH")
        ?? throw new InvalidOperationException("Set PROFILE_PATH to your local BepInEx profile directory.");

    internal static readonly string Managed = ResolveManaged();
    internal static bool IsServer { get; private set; }

    private static int Main(string[] args)
    {
        IsServer = false;
        var nunitArgs = new List<string>(args.Length);

        for (int index = 0; index < args.Length; index++)
        {
            if (args[index] == "--mode" && index + 1 < args.Length)
                IsServer = args[++index] == "server";
            else
                nunitArgs.Add(args[index]);
        }

        AppDomain.CurrentDomain.AssemblyResolve += Resolve;

        try
        {
            InitializeBepInEx();
            return RunTests(nunitArgs.ToArray());
        }
        catch (Exception exception)
        {
            SysConsole.Error.WriteLine(exception);
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitializeBepInEx()
    {
        string sandbox = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox");
        AccessTools
            .Method(typeof(BepInEx.Paths), "SetExecutablePath")
            .Invoke(
                null,
                [
                    typeof(Program).Assembly.Location,
                    Path.Combine(sandbox, "BepInEx"),
                    Managed,
                    new[] { Path.Combine(Profile, "BepInEx", "core") },
                ]
            );

        var threading = (BepInEx.ThreadingHelper)
            FormatterServices.GetUninitializedObject(typeof(BepInEx.ThreadingHelper));

        IntPtr pointer = Marshal.AllocHGlobal(8);
        Marshal.WriteInt64(pointer, 1);
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(threading, pointer);
        AccessTools.Field(typeof(BepInEx.ThreadingHelper), "_invokeLock").SetValue(threading, new object());
        AccessTools.Field(typeof(BepInEx.ThreadingHelper), "<Instance>k__BackingField").SetValue(null, threading);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunTests(string[] args) => new AutoRun().Execute(args);

    private static string ResolveManaged()
    {
        string game =
            Environment.GetEnvironmentVariable("VALHEIM_PATH")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Steam",
                "steamapps",
                "common",
                "Valheim"
            );

        string client = Path.Combine(game, "valheim_Data", "Managed");
        string server = Path.Combine(game, "valheim_server_Data", "Managed");
        bool hasClient = File.Exists(Path.Combine(client, "assembly_valheim.dll"));
        bool hasServer = File.Exists(Path.Combine(server, "assembly_valheim.dll"));
        if (hasClient == hasServer)
        {
            throw new DirectoryNotFoundException(
                $"Expected one client or dedicated-server Managed directory under {game}."
            );
        }

        return hasClient ? client : server;
    }

    private static Assembly? Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name + ".dll";
        string core = Path.Combine(Profile, "BepInEx", "core", name);
        string game = Path.Combine(Managed, name);
        string? file;
        if (File.Exists(core))
            file = core;
        else if (File.Exists(game))
            file = game;
        else
            file = Directory
                .GetFiles(Path.Combine(Profile, "BepInEx", "plugins"), name, SearchOption.AllDirectories)
                .FirstOrDefault();

        return file == null ? null : Assembly.LoadFrom(file);
    }
}
