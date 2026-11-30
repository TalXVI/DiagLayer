using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DiagLayer
{
    // Tracks player items across quick-stack/restock bursts until everything settles.
    // MUC yanks the whole stack up front and bounces leftovers back a moment later, so you can't
    // trust one op's delta until the player stops mashing the key and touched chests reload.
    internal static class ItemLedger
    {
        private const float PlayerQuiet = 0.5f;
        private const float BurstQuiet = 3f;
        private const float BurstLimit = 15f;

        private static readonly AccessTools.FieldRef<InventoryGui, Container> openChest = AccessTools.FieldRefAccess<
            InventoryGui,
            Container
        >("m_currentContainer");

        private sealed class Burst
        {
            internal float Last;
            internal int Count;
            internal DateTime Started;
            internal readonly List<string> Operations = [];
            internal required Dictionary<string, int> Player;
            internal readonly Dictionary<ZDOID, (Container Chest, Dictionary<string, int> Before)> Chests = [];

            // Nearest out-of-range chest holding something the player had, just to explain why stuff didn't stack
            internal Dictionary<string, (ZDOID Chest, float Distance)> Beyond = [];
        }

        private static Burst? burst;
        private static Inventory? watched;
        private static Dictionary<string, int> baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        private static float changed = -1;

        internal static void InventoryChanged(Inventory inventory)
        {
            if (watched != null && ReferenceEquals(inventory, watched))
            {
                changed = Time.unscaledTime;
            }
        }

        internal static Container[] BeginOperation(
            string name,
            Player player,
            IEnumerable<Container> chests,
            IEnumerable<(Container Chest, float Distance)> outside
        )
        {
            if (!ReferenceEquals(player, Player.m_localPlayer))
                return [];

            Watch(player.GetInventory());
            Flush();
            burst ??= new Burst { Started = DateTime.UtcNow, Player = Counts(player.GetInventory()) };
            burst.Last = Time.unscaledTime;
            burst.Count++;

            if (burst.Operations.Count == 0 || burst.Operations[burst.Operations.Count - 1] != name)
            {
                burst.Operations.Add(name);
            }

            var joined = new List<Container>();
            foreach (Container chest in chests)
            {
                if (ContainerTracker.IdOf(chest) is ZDOID id && !burst.Chests.ContainsKey(id))
                {
                    burst.Chests[id] = (chest, Counts(chest.GetInventory()));
                    joined.Add(chest);
                }
            }

            var carried = new HashSet<string>(
                player
                    .GetInventory()
                    .GetAllItems()
                    .Where(item => item?.m_shared != null)
                    .Select(item => item.m_shared.m_name),
                StringComparer.Ordinal
            );

            burst.Beyond = new Dictionary<string, (ZDOID, float)>(StringComparer.Ordinal);

            foreach ((Container Chest, float Distance) entry in outside)
                TrackOutside(entry, carried);

            return joined.ToArray();
        }

        private static void TrackOutside((Container Chest, float Distance) entry, HashSet<string> carried)
        {
            if (burst == null || ContainerTracker.IdOf(entry.Chest) is not ZDOID id)
                return;

            foreach (ItemDrop.ItemData item in entry.Chest.GetInventory().GetAllItems())
            {
                if (item?.m_shared == null)
                    continue;

                bool beyond =
                    carried.Contains(item.m_shared.m_name)
                    && (
                        !burst.Beyond.TryGetValue(item.m_shared.m_name, out (ZDOID Chest, float Distance) nearest)
                        || entry.Distance < nearest.Distance
                    );

                if (beyond)
                    burst.Beyond[item.m_shared.m_name] = (id, entry.Distance);
            }
        }

        // Reset baseline after the op since it already logged its own delta
        internal static void EndOperation(Player player)
        {
            if (!ReferenceEquals(player, Player.m_localPlayer) || burst == null)
                return;

            baseline = Counts(player.GetInventory());
            changed = -1;
            burst.Last = Time.unscaledTime;
        }

        internal static void Tick()
        {
            Player? player = Player.m_localPlayer;
            if (player == null)
            {
                watched = null;
                burst = null;
                return;
            }

            Watch(player.GetInventory());
            float now = Time.unscaledTime;
            if (changed >= 0 && now - changed >= PlayerQuiet)
                Flush();

            if (burst == null)
                return;

            float quiet = now - burst.Last;
            if (quiet < BurstQuiet)
                return;

            bool pending = burst.Chests.Values.Any(entry =>
                ContainerTracker.LiveZdo(entry.Chest) is ZDO zdo
                && ContainerTracker.LoadedRevision(entry.Chest) != zdo.DataRevision
            );

            if (pending && quiet < BurstLimit)
                return;

            Flush();
            Settle(player, pending);
        }

        private static void Watch(Inventory inventory)
        {
            if (ReferenceEquals(inventory, watched))
                return;

            // Different inventory instance (respawn after dying, etc.), drop any old burst
            watched = inventory;
            baseline = Counts(inventory);
            changed = -1;
            burst = null;
        }

        private static void Flush()
        {
            if (watched == null || changed < 0)
                return;

            changed = -1;
            Dictionary<string, int> current = Counts(watched);
            Dictionary<string, int> delta = ChestDiagnostics.Delta(baseline, current);
            baseline = current;

            if (delta.Count == 0)
                return;

            Container? open = InventoryGui.instance == null ? null : openChest(InventoryGui.instance);
            ChestDiagnostics.Record(
                "player-items",
                open,
                "delta=" + ChestDiagnostics.Format(delta) + (open == null ? ";open_chest=none" : ";open_chest=this")
            );
        }

        private static void Accumulate(
            KeyValuePair<ZDOID, (Container Chest, Dictionary<string, int> Before)> entry,
            Dictionary<string, int> net,
            List<string> moved,
            List<string> unloaded
        )
        {
            if (ContainerTracker.LiveZdo(entry.Value.Chest) == null)
            {
                unloaded.Add(entry.Key.ToString());
                return;
            }

            Dictionary<string, int> delta = ChestDiagnostics.Delta(
                entry.Value.Before,
                Counts(entry.Value.Chest.GetInventory())
            );

            if (delta.Count == 0)
                return;

            moved.Add(entry.Key + " " + ChestDiagnostics.Format(delta));

            foreach (KeyValuePair<string, int> change in delta)
            {
                net[change.Key] = (net.TryGetValue(change.Key, out int value) ? value : 0) + change.Value;
            }
        }

        private static void Settle(Player player, bool pending)
        {
            if (burst is not { } settled)
                return;

            burst = null;
            Dictionary<string, int> playerDelta = ChestDiagnostics.Delta(settled.Player, Counts(player.GetInventory()));
            var net = new Dictionary<string, int>(playerDelta, StringComparer.Ordinal);
            var moved = new List<string>();
            var unloaded = new List<string>();
            foreach (KeyValuePair<ZDOID, (Container Chest, Dictionary<string, int> Before)> entry in settled.Chests)
                Accumulate(entry, net, moved, unloaded);

            foreach (string key in net.Where(entry => entry.Value == 0).Select(entry => entry.Key).ToArray())
            {
                net.Remove(key);
            }

            bool verified = unloaded.Count == 0 && !pending;

            var kept = new HashSet<string>(
                player
                    .GetInventory()
                    .GetAllItems()
                    .Where(item => item?.m_shared != null)
                    .Select(item => item.m_shared.m_name),
                StringComparer.Ordinal
            );

            string[] beyond = settled
                .Beyond.Where(entry => kept.Contains(entry.Key))
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry =>
                    entry.Key
                    + " "
                    + entry.Value.Chest
                    + " "
                    + entry.Value.Distance.ToString("0.#", CultureInfo.InvariantCulture)
                    + "m"
                )
                .ToArray();

            string details =
                "operations="
                + settled.Count
                + "("
                + string.Join(",", settled.Operations)
                + ")"
                + ";span="
                + (DateTime.UtcNow - settled.Started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                + "s"
                + ";player_delta="
                + ChestDiagnostics.Format(playerDelta)
                + ";chest_deltas="
                + (moved.Count == 0 ? "none" : string.Join(", ", moved))
                + ";unaccounted="
                + ChestDiagnostics.Format(net)
                + (unloaded.Count == 0 ? "" : ";unchecked_unloaded=" + string.Join(",", unloaded))
                + (pending ? ";unchecked_not_loaded=true" : "")
                + (beyond.Length == 0 ? "" : ";beyond_range=" + string.Join(", ", beyond));

            bool unbalanced = net.Count > 0 && verified;
            ChestDiagnostics.Record(
                "operation-settled",
                null,
                details,
                unbalanced ? Severity.Warning : Severity.Info,
                unbalanced
                    ? "Items appeared or vanished across the player and the chests in range. "
                        + "Negative counts left both; another player or your own pickup, use or crafting "
                        + "in the same seconds can also explain a difference."
                    : ""
            );
        }

        private static Dictionary<string, int> Counts(Inventory inventory) =>
            ChestDiagnostics.Counts(new[] { inventory });

        internal static void Reset()
        {
            burst = null;
            watched = null;
            baseline = new Dictionary<string, int>(StringComparer.Ordinal);
            changed = -1;
        }
    }
}
