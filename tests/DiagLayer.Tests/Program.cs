using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NUnitLite;
using SysConsole = System.Console;

internal static class Program
{
    internal static readonly string Profile =
        Environment.GetEnvironmentVariable("PROFILE_PATH")
        ?? throw new InvalidOperationException("Set PROFILE_PATH to your local BepInEx profile directory.");

    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;

        try
        {
            InitializeBepInEx();
            return RunTests(args);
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
                    null,
                    new[] { Path.Combine(Profile, "BepInEx", "core") },
                ]
            );
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunTests(string[] args) => new AutoRun().Execute(args);

    private static Assembly? Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name + ".dll";
        string core = Path.Combine(Profile, "BepInEx", "core", name);
        string? file;
        if (File.Exists(core))
            file = core;
        else
            file = Directory
                .GetFiles(Path.Combine(Profile, "BepInEx", "plugins"), name, SearchOption.AllDirectories)
                .FirstOrDefault();

        return file == null ? null : Assembly.LoadFrom(file);
    }
}
