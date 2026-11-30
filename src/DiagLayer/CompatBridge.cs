using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using UnityEngine;
using OperationCallback = System.Func<
    string,
    Player,
    float,
    (
        System.Action<
            System.Collections.Generic.IReadOnlyList<Container>,
            System.Collections.Generic.IReadOnlyList<(Container Chest, float Distance)>
        > TrackChests,
        System.Action<System.Exception?> End
    )?
>;

namespace DiagLayer
{
    // Hooks CrossModCompat's (or the older DeepNorthCompat's) CompatEvents if it's installed. All optional.
    internal static class CompatBridge
    {
        private static readonly Action<string, Container?, string, int, string> onEventHandler = HandleEvent;
        private static readonly Func<string, Action?> onOperationScopeHandler = HandleOperationScope;

        private static readonly Func<
            Player,
            string,
            IReadOnlyList<Inventory>,
            bool,
            Action<Exception?>?
        > onCraftHandler = HandleCraft;

        private static readonly OperationCallback onOperationHandler = HandleOperation;

        private static Type? attachedType;
        private static IDisposable? registration;
        private static MethodInfo? patchOutcomesMethod;
        private static PropertyInfo? chestSettingsSummaryProperty;
        private static PropertyInfo? isIdleSettledProperty;
        private static PropertyInfo? idleSyncStatsProperty;

        internal static bool Attached => registration != null;

        internal static void Attach()
        {
            if (registration != null)
                return;

            // CrossModCompat first, DeepNorthCompat is the old name for it
            foreach (string mod in new[] { KnownMods.CrossModCompat, KnownMods.DeepNorthCompat })
            {
                if (!Chainloader.PluginInfos.TryGetValue(mod, out BepInEx.PluginInfo? info) || info.Instance == null)
                    continue;

                Type? events = info.Instance.GetType().Assembly.GetType(mod + ".CompatEvents", throwOnError: false);
                if (events == null)
                {
                    DiagLog.Info("DiagLayer: " + mod + " has no CompatEvents; skipping " + mod + " events.");
                    return;
                }

                Attach(events);
                return;
            }
        }

        internal static void Attach(Type eventsType)
        {
            if (attachedType == eventsType && registration != null)
                return;

            Detach();
            string type = eventsType.FullName;
            string mod = eventsType.Assembly.GetName().Name;

            try
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                MethodInfo? register = eventsType.GetMethod(
                    "Register",
                    flags,
                    null,
                    [
                        onEventHandler.GetType(),
                        onOperationScopeHandler.GetType(),
                        onCraftHandler.GetType(),
                        onOperationHandler.GetType(),
                    ],
                    null
                );

                if (register == null || !typeof(IDisposable).IsAssignableFrom(register.ReturnType))
                {
                    DiagLog.Warning("DiagLayer: " + type + " signature did not match; skipping " + mod + " events.");
                    return;
                }

                if (
                    register.Invoke(null, [onEventHandler, onOperationScopeHandler, onCraftHandler, onOperationHandler])
                    is not IDisposable handle
                )
                {
                    DiagLog.Warning("DiagLayer: " + type + " already has an observer; skipping " + mod + " events.");
                    return;
                }

                attachedType = eventsType;
                registration = handle;
                patchOutcomesMethod = eventsType.GetMethod("PatchOutcomes", flags, null, Type.EmptyTypes, null);
                chestSettingsSummaryProperty = eventsType.GetProperty("ChestSettingsSummary", flags);
                isIdleSettledProperty = eventsType.GetProperty("IsIdleSettled", flags);
                idleSyncStatsProperty = eventsType.GetProperty("IdleSyncStats", flags);
                DiagLog.Info("DiagLayer: attached to " + type + ".");
            }
            catch (Exception error)
            {
                Detach();
                DiagLog.Warning("DiagLayer: could not attach to " + type + "; skipping " + mod + " events. " + error);
            }
        }

        internal static void Detach()
        {
            IDisposable? handle = registration;
            registration = null;
            attachedType = null;
            patchOutcomesMethod = null;
            chestSettingsSummaryProperty = null;
            isIdleSettledProperty = null;
            idleSyncStatsProperty = null;

            if (handle == null)
                return;

            try
            {
                handle.Dispose();
            }
            catch (Exception error)
            {
                DiagLog.Warning("DiagLayer: could not detach CompatEvents registration: " + error.Message);
            }
        }

        internal static string PatchOutcomes()
        {
            if (patchOutcomesMethod != null)
            {
                try
                {
                    if (patchOutcomesMethod.Invoke(null, null) is string outcomes && outcomes.Length > 0)
                        return outcomes;
                }
                catch (Exception error)
                {
                    ChestDiagnostics.Fault("CompatBridge.PatchOutcomes", error);
                }
            }

            return "DiagLayer " + typeof(Plugin).Assembly.GetName().Version.ToString(3);
        }

        internal static string? ChestSettingsSummary()
        {
            if (chestSettingsSummaryProperty?.GetValue(null) is not Func<string> reader)
                return null;

            try
            {
                return reader();
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("CompatBridge.ChestSettingsSummary", error);
                return null;
            }
        }

        internal static bool IsIdleSettled(ZSyncTransform sync)
        {
            if (isIdleSettledProperty?.GetValue(null) is not Func<ZSyncTransform, bool> reader)
                return false;

            try
            {
                return reader(sync);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("CompatBridge.IsIdleSettled", error);
                return false;
            }
        }

        internal static (bool Active, int Settled, long Skipped, long Checked)? IdleSyncStats()
        {
            if (
                idleSyncStatsProperty?.GetValue(null)
                is not Func<(bool Active, int Settled, long Skipped, long Checked)> reader
            )
                return null;

            try
            {
                return reader();
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("CompatBridge.IdleSyncStats", error);
                return null;
            }
        }

        private static void HandleEvent(string kind, Container? chest, string details, int severity, string extra)
        {
            try
            {
                Severity level = severity switch
                {
                    1 => Severity.Warning,
                    2 => Severity.Problem,
                    _ => Severity.Info,
                };

                ChestDiagnostics.Record(kind, chest, details, level, extra);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("CompatBridge.Event", error);
            }
        }

        private static Action? HandleOperationScope(string operation)
        {
            string previous = ChestDiagnostics.Operation;
            ChestDiagnostics.Operation = operation;
            return () => ChestDiagnostics.Operation = previous;
        }

        private static Action<Exception?>? HandleCraft(
            Player player,
            string description,
            IReadOnlyList<Inventory> inventories,
            bool unmeasured
        )
        {
            if (!ChestDiagnostics.Enabled)
                return null;

            Dictionary<string, int> before;
            try
            {
                before = ChestDiagnostics.Counts(inventories);
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("CompatBridge.BeginCraft", error);
                return null;
            }

            return exception =>
            {
                try
                {
                    Dictionary<string, int> delta = ChestDiagnostics.Delta(
                        before,
                        ChestDiagnostics.Counts(inventories)
                    );
                    CraftingStation? station = player.GetCurrentCraftingStation();
                    ClassifyCraft(delta, unmeasured, station, exception, out string kind, out Severity severity);
                    ChestDiagnostics.Record(
                        kind,
                        null,
                        description
                            + ";delta="
                            + ChestDiagnostics.Format(delta)
                            + (unmeasured ? ";note=some sources have no inventory and are not counted" : ""),
                        severity,
                        exception == null ? "" : exception.ToString()
                    );
                }
                catch (Exception error)
                {
                    ChestDiagnostics.Fault("CompatBridge.EndCraft", error);
                }
            };
        }

        private static void ClassifyCraft(
            Dictionary<string, int> delta,
            bool unmeasured,
            CraftingStation? station,
            Exception? exception,
            out string kind,
            out Severity severity
        )
        {
            bool gained = delta.Values.Any(value => value > 0);
            bool lost = delta.Values.Any(value => value < 0);
            kind = "craft-result";
            severity = Severity.Info;

            if (exception != null)
            {
                kind = "craft-exception";
                severity = Severity.Problem;
            }
            else if (gained && !lost)
            {
                kind = "craft-output-without-consumption";
                severity = unmeasured ? Severity.Warning : Severity.Problem;
            }
            // Upgrade stations can eat mats and still fail the roll
            else if (lost && !gained)
            {
                kind = "craft-consumed-without-output";
                severity = station != null && station.m_upgrader ? Severity.Warning : Severity.Problem;
            }
        }

        private static (
            Action<IReadOnlyList<Container>, IReadOnlyList<(Container Chest, float Distance)>> TrackChests,
            Action<Exception?> End
        )? HandleOperation(string operation, Player player, float range)
        {
            if (!ChestDiagnostics.Enabled)
                return null;

            string previous = ChestDiagnostics.Operation;
            ChestDiagnostics.Operation = operation;
            Dictionary<string, int>? before = null;

            try
            {
                Vector3 position = player.transform.position;
                before = ChestDiagnostics.Counts(new[] { player.GetInventory() });
                ChestDiagnostics.Record(
                    "operation-start",
                    null,
                    "range="
                        + range
                        + ";position="
                        + WorldProbe.Text(position)
                        + ";player_items="
                        + ChestDiagnostics.Items(player.GetInventory())
                );
            }
            catch (Exception error)
            {
                ChestDiagnostics.Fault("CompatBridge.BeginOperation", error);
            }

            void TrackChests(
                IReadOnlyList<Container> refreshed,
                IReadOnlyList<(Container Chest, float Distance)> outside
            )
            {
                try
                {
                    Container[] joined = ItemLedger.BeginOperation(operation, player, refreshed, outside);
                    foreach (Container chest in joined)
                        ChestDiagnostics.Record("operation-chest", chest);
                }
                catch (Exception error)
                {
                    ChestDiagnostics.Fault("ItemLedger.BeginOperation", error);
                }
            }

            void End(Exception? exception)
            {
                try
                {
                    if (before == null)
                        return;

                    ChestDiagnostics.Record(
                        "operation-end",
                        null,
                        "player_delta="
                            + ChestDiagnostics.Format(
                                ChestDiagnostics.Delta(before, ChestDiagnostics.Counts(new[] { player.GetInventory() }))
                            )
                            + (exception == null ? "" : ";exception=" + exception),
                        exception == null ? Severity.Info : Severity.Problem
                    );
                    ItemLedger.EndOperation(player);
                }
                catch (Exception error)
                {
                    ChestDiagnostics.Fault("CompatBridge.EndOperation", error);
                }
                finally
                {
                    ChestDiagnostics.Operation = previous;
                }
            }

            return (TrackChests, End);
        }
    }
}
