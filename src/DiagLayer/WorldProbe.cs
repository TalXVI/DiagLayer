using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DiagLayer
{
    // Read-only snapshot of terrain, base areas, creatures, and synced objects around a point for /dl_report
    internal static class WorldProbe
    {
        internal const string Legend =
            "What this peer holds at the position the report was requested from. The client and server reports each "
            + "carry this block for the same point, so compare them line by line. `ground` is the terrain collider "
            + "that creatures and spawn checks use. `generated` is the height before any edit, `stored` is the "
            + "saved terrain edit and `applied` is how much of it this peer's terrain shows. `LIMITED` marks a peer "
            + "that applies less than the level edit it stores, which happens when its terrain height limit is lower "
            + "than the one used to make the edit. `owner` is `self`, `server`, `none` or a peer ID. A creature line ends with "
            + "`BELOW GROUND` when the creature is more than 1 m under this peer's terrain. In the synced-object "
            + "census, `settled` means the next vanilla sync would change nothing, and `skipped` counts sync calls "
            + "the patch avoided.";

        private const float AreaRange = 150f;
        private const float CreatureRange = 64f;
        private const int AreaLimit = 30;
        private const int CreatureLimit = 25;
        private const int PrefabLimit = 15;
        private static readonly string[] TerrainMethods = ["LevelTerrain", "RaiseTerrain", "ApplyToHeightmap"];

        private static readonly AccessTools.FieldRef<Heightmap, HeightmapBuilder.HMBuildData> buildData =
            AccessTools.FieldRefAccess<Heightmap, HeightmapBuilder.HMBuildData>("m_buildData");

        private static readonly AccessTools.FieldRef<TerrainComp, float[]> levelDelta = AccessTools.FieldRefAccess<
            TerrainComp,
            float[]
        >("m_levelDelta");

        private static readonly AccessTools.FieldRef<TerrainComp, float[]> smoothDelta = AccessTools.FieldRefAccess<
            TerrainComp,
            float[]
        >("m_smoothDelta");

        private static readonly AccessTools.FieldRef<TerrainComp, ZNetView> terrainView = AccessTools.FieldRefAccess<
            TerrainComp,
            ZNetView
        >("m_nview");

        private static readonly AccessTools.FieldRef<TerrainComp, int> operations = AccessTools.FieldRefAccess<
            TerrainComp,
            int
        >("m_operations");

        private static readonly AccessTools.FieldRef<List<SpawnSystem>> spawnSystems = AccessTools.StaticFieldRefAccess<
            List<SpawnSystem>
        >(AccessTools.Field(typeof(SpawnSystem), "m_instances"));

        internal static string[] Capture(Vector3 point, ZDOID looked)
        {
            var lines = new List<string>();
            Line(
                lines,
                "position",
                () =>
                    Text(point)
                    + "; zone "
                    + Zone(point)
                    + "; water level "
                    + (ZoneSystem.instance == null ? "unknown" : Number(ZoneSystem.instance.m_waterLevel))
            );
            float? ground = null;

            Line(
                lines,
                "ground",
                () =>
                {
                    ground = Ground(point);
                    return ground == null
                        ? "no terrain collider here. This peer has not loaded the zone."
                        : Number(ground.Value);
                }
            );

            Part(lines, "terrain", () => Terrain(lines, point));
            Line(lines, "terrain hooks", Hooks);
            Line(
                lines,
                "height limit mod",
                () =>
                    Mod(
                        "digitalroot.mods.heightmapunlimitedjvl",
                        key => key.EndsWith(" Height", StringComparison.Ordinal)
                    )
            );
            Line(lines, "spawn system", () => Spawner(point));
            Line(
                lines,
                "workbench mod",
                () =>
                    Mod("Azumatt.AzuWorkbenchTweaks", key => key.StartsWith("WorkBenchRange", StringComparison.Ordinal))
            );
            Part(lines, "base protection", () => Areas(lines, point, ground));
            Part(lines, "creatures", () => Creatures(lines, point, looked));
            Part(lines, "synced objects", () => Synced(lines));
            return lines.ToArray();
        }

        private static void Part(List<string> lines, string name, Action capture)
        {
            try
            {
                capture();
            }
            catch (Exception error)
            {
                lines.Add(name + ": unavailable (" + error.GetType().Name + ": " + error.Message.Split('\n')[0] + ")");
            }
        }

        private static void Line(List<string> lines, string name, Func<string> value) =>
            Part(lines, name, () => lines.Add(name + ": " + value()));

        private static float? Ground(Vector3 point) =>
            ZoneSystem.instance != null && ZoneSystem.instance.GetGroundHeight(point, out float height) ? height : null;

        private static void Terrain(List<string> lines, Vector3 point)
        {
            var map = Heightmap.FindHeightmap(point);
            if (map == null)
            {
                lines.Add("heightmap: none loaded here");
                return;
            }

            HeightmapBuilder.HMBuildData? data = buildData(map);
            List<float>? generated = data?.m_baseHeights;
            int side = map.m_width + 1;
            if (generated == null || generated.Count != side * side)
            {
                lines.Add("heightmap: loaded, but its generated heights are not ready");
                return;
            }

            map.WorldToVertex(point, out int x, out int y);

            int index = y * side + x;
            float lift = map.transform.position.y;
            float applied = map.GetHeight(x, y) - generated[index];

            string heights =
                "heightmap: nearest vertex "
                + Number(map.GetHeight(x, y) + lift)
                + "; generated "
                + Number(generated[index] + lift)
                + "; applied "
                + Signed(applied);

            var edits = TerrainComp.FindTerrainCompiler(point);
            if (edits == null)
            {
                lines.Add(heights);
                lines.Add("terrain edits: none stored for this zone on this peer");
                return;
            }

            float[] level = levelDelta(edits);
            float[] smooth = smoothDelta(edits);
            float stored = level[index] + smooth[index];
            lines.Add(
                heights
                    + "; stored "
                    + Signed(stored)
                    + " (level "
                    + Signed(level[index])
                    + ", smooth "
                    + Signed(smooth[index])
                    + "); "
                    + Verdict(level[index], smooth[index], applied)
            );
            Scan(lines, edits, map, generated, level, smooth, side);
        }

        private static void Scan(
            List<string> lines,
            TerrainComp edits,
            Heightmap map,
            List<float> generated,
            float[] level,
            float[] smooth,
            int side
        )
        {
            int edited = 0;
            int limited = 0;
            float low = float.MaxValue;
            float high = float.MinValue;
            for (int i = 0; i < level.Length; i++)
            {
                float change = level[i] + smooth[i];
                if (change == 0)
                    continue;

                edited++;
                low = Math.Min(low, change);
                high = Math.Max(high, change);

                if (Limited(level[i], smooth[i], map.GetHeight(i % side, i / side) - generated[i]))
                    limited++;
            }

            ZNetView? view = terrainView(edits);
            lines.Add(
                "terrain edits in this zone: owner "
                    + Owner(view)
                    + "; "
                    + operations(edits)
                    + " operations; "
                    + edited
                    + " edited vertices"
                    + (
                        edited == 0
                            ? ""
                            : ", stored from " + Signed(low) + " to " + Signed(high) + "; " + limited + " LIMITED"
                    )
            );
        }

        private static bool Capped(float stored, float applied) =>
            Math.Abs(stored) - Math.Abs(applied) > 0.1f && stored * applied >= 0;

        // The game caps the level part at 8 m, then smoothing can add another meter that gets cut off on every peer.
        // Only a level part past the cap means someone with a higher limit made the edit.
        private static bool Limited(float level, float smooth, float applied) =>
            Capped(level + smooth, applied) && Capped(level, applied);

        private static string Verdict(float level, float smooth, float applied)
        {
            float stored = level + smooth;
            if (Limited(level, smooth, applied))
                return "LIMITED: this peer stores " + Signed(stored) + " and applies " + Signed(applied);

            if (Capped(stored, applied))
                return "applied up to this peer's height limit";

            if (Math.Abs(stored - applied) > 0.1f)
                return "applied differs from stored";

            return stored == 0 ? "not edited" : "applied in full";
        }

        private static string Hooks() =>
            string.Join(
                "; ",
                TerrainMethods.Select(name =>
                {
                    MethodInfo method = AccessTools.DeclaredMethod(typeof(TerrainComp), name);
                    if (method == null)
                        return name + " not found";

                    Patches patches = Harmony.GetPatchInfo(method);

                    List<string> owners =
                        patches == null
                            ? []
                            : patches
                                .Transpilers.Select(patch => "transpiler " + patch.owner)
                                .Concat(patches.Prefixes.Select(patch => "prefix " + patch.owner))
                                .Concat(patches.Postfixes.Select(patch => "postfix " + patch.owner))
                                .Concat(patches.Finalizers.Select(patch => "finalizer " + patch.owner))
                                .Concat(patches.ILManipulators.Select(patch => "il manipulator " + patch.owner))
                                .ToList();

                    return name + " " + (owners.Count == 0 ? "none" : string.Join(", ", owners));
                })
            );

        private static string Mod(string guid, Func<string, bool> wanted)
        {
            if (!Chainloader.PluginInfos.TryGetValue(guid, out BepInEx.PluginInfo? info))
                return guid + " absent";

            ConfigFile? config = info.Instance == null ? null : info.Instance.Config;

            string settings =
                config == null
                    ? "settings unavailable"
                    : string.Join(
                        "; ",
                        config
                            .Keys.Where(key => wanted(key.Key))
                            .Select(key =>
                                key.Key + " = " + Convert.ToString(config[key].BoxedValue, CultureInfo.InvariantCulture)
                            )
                    );

            return guid
                + " "
                + info.Metadata.Version
                + "; "
                + (settings.Length == 0 ? "no matching settings" : settings);
        }

        private static string Spawner(Vector3 point)
        {
            List<SpawnSystem> systems = spawnSystems();
            Vector2s zone = ZoneSystem.GetZone(point);

            SpawnSystem? system = systems.Find(candidate => ZoneSystem.GetZone(candidate.transform.position) == zone);

            if (system == null)
                return "none loaded for this zone (" + systems.Count + " loaded on this peer)";

            return "owner " + Owner(system.GetComponent<ZNetView>());
        }

        private static void Areas(List<string> lines, Vector3 point, float? ground)
        {
            Vector3 floor = ground == null ? point : new Vector3(point.x, ground.Value, point.z);
            lines.Add(
                "base protection at position: "
                    + Protector(point)
                    + (ground == null ? "" : "; at ground: " + Protector(floor))
            );

            (EffectArea Area, Collider Collider, Vector3 Centre, float Radius, float Distance)[] areas = EffectArea
                .GetAllAreas()
                .Where(area => (area.m_type & EffectArea.Type.PlayerBase) != 0)
                .Select(area => (Area: area, Collider: area.GetComponent<Collider>()))
                .Select(entry => (entry.Area, entry.Collider, Sphere: Sphere(entry.Collider)))
                .Select(entry =>
                    (
                        entry.Area,
                        entry.Collider,
                        entry.Sphere.Centre,
                        entry.Sphere.Radius,
                        Distance: Vector3.Distance(entry.Sphere.Centre, point)
                    )
                )
                .Where(entry => entry.Distance <= AreaRange)
                .OrderBy(entry => entry.Distance)
                .ToArray();

            lines.Add(
                "base areas within "
                    + Number(AreaRange)
                    + " m: "
                    + areas.Length
                    + (
                        areas.Length == 0
                            ? ""
                            : " ("
                                + string.Join(
                                    ", ",
                                    areas
                                        .GroupBy(entry => Name(entry.Area) + " r=" + Number(entry.Radius))
                                        .OrderByDescending(group => group.Count())
                                        .Select(group => group.Key + " x" + group.Count())
                                )
                                + ")"
                    )
            );

            foreach (
                (EffectArea Area, Collider Collider, Vector3 Centre, float Radius, float Distance) entry in areas.Take(
                    AreaLimit
                )
            )
            {
                ZNetView view = entry.Area.GetComponentInParent<ZNetView>();
                CraftingStation station = entry.Area.GetComponentInParent<CraftingStation>();
                lines.Add(
                    "  "
                        + Name(entry.Area)
                        + " id="
                        + Id(view)
                        + " owner="
                        + Owner(view)
                        + " centre="
                        + Text(entry.Centre)
                        + " radius="
                        + Number(entry.Radius)
                        + (
                            entry.Collider is SphereCollider sphere
                                ? " collider_radius=" + Number(sphere.radius)
                                : " collider=" + entry.Collider.GetType().Name
                        )
                        + (station == null ? "" : " build_range=" + Number(station.m_rangeBuild))
                        + (entry.Collider.enabled ? "" : " DISABLED")
                        + " distance="
                        + Number(entry.Distance)
                        + " covers_position="
                        + YesNo(entry.Distance <= entry.Radius)
                        + (
                            ground == null
                                ? ""
                                : " covers_ground=" + YesNo(Vector3.Distance(entry.Centre, floor) <= entry.Radius)
                        )
                );
            }

            if (areas.Length > AreaLimit)
                lines.Add("  (" + (areas.Length - AreaLimit) + " farther areas not listed)");
        }

        private static string Protector(Vector3 point)
        {
            var area = EffectArea.IsPointInsideArea(point, EffectArea.Type.PlayerBase);
            return area == null ? "no" : "yes, " + Name(area) + " id=" + Id(area.GetComponentInParent<ZNetView>());
        }

        // Compute from the collider directly since Unity gives disabled colliders empty bounds
        private static (Vector3 Centre, float Radius) Sphere(Collider collider)
        {
            if (collider is not SphereCollider sphere)
                return (collider.bounds.center, collider.bounds.extents.x);

            Vector3 scale = sphere.transform.lossyScale;
            return (
                sphere.transform.TransformPoint(sphere.center),
                sphere.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z))
            );
        }

        private static string Name(Component part)
        {
            ZNetView view = part.GetComponentInParent<ZNetView>();
            return Utils.GetPrefabName((view != null ? view.gameObject : part.gameObject).name);
        }

        private static void Creatures(List<string> lines, Vector3 point, ZDOID looked)
        {
            bool Looked(Character creature) => !looked.IsNone() && creature.GetZDOID() == looked;

            (Character Creature, float Distance)[] near = Character
                .GetAllCharacters()
                .Where(creature => creature != null && !creature.IsPlayer())
                .Select(creature =>
                    (Creature: creature, Distance: Vector3.Distance(creature.transform.position, point))
                )
                .Where(entry => entry.Distance <= CreatureRange || Looked(entry.Creature))
                .OrderBy(entry => entry.Distance)
                .ToArray();

            lines.Add(
                "creatures within "
                    + Number(CreatureRange)
                    + " m: "
                    + near.Count(entry => entry.Distance <= CreatureRange)
                    + (looked.IsNone() ? "" : "; `*` marks the one the player looked at")
            );
            (Character Creature, float Distance)[] shown = near.Where(
                    (entry, index) => index < CreatureLimit || Looked(entry.Creature)
                )
                .ToArray();

            foreach ((Character Creature, float Distance) entry in shown)
                lines.Add(CreatureLine(entry.Creature, entry.Distance, Looked(entry.Creature)));

            if (near.Length > shown.Length)
                lines.Add("  (" + (near.Length - shown.Length) + " farther creatures not listed)");

            if (looked.IsNone() || Array.Exists(shown, entry => Looked(entry.Creature)))
                return;

            ZDO? record = ZDOMan.instance.GetZDO(looked);
            lines.Add(
                "* looked-at creature id="
                    + looked
                    + ": "
                    + (
                        record == null
                            ? "unknown to this peer"
                            : "known but not instantiated on this peer; owner="
                                + Owner(record.GetOwner())
                                + " position="
                                + Text(record.GetPosition())
                    )
            );
        }

        private static string CreatureLine(Character creature, float distance, bool marked)
        {
            Vector3 position = creature.transform.position;
            float? ground = Ground(position);
            return (marked ? "* " : "  ")
                + Utils.GetPrefabName(creature.gameObject.name)
                + " id="
                + creature.GetZDOID()
                + " owner="
                + Owner(creature.GetOwner())
                + " tamed="
                + YesNo(creature.IsTamed())
                + " position="
                + Text(position)
                + " ground="
                + (ground == null ? "none" : Number(ground.Value))
                + " liquid="
                + Number(creature.GetLiquidLevel())
                + " swimming="
                + YesNo(creature.IsSwimming())
                + " distance="
                + Number(distance)
                + (
                    ground != null && position.y < ground.Value - 1f
                        ? " BELOW GROUND by " + Number(ground.Value - position.y) + " m"
                        : ""
                );
        }

        private static void Tally(ZSyncTransform sync, SyncedCounts totals, Dictionary<string, SyncedCounts> prefabs)
        {
            ZNetView? view = sync.GetComponent<ZNetView>();
            ZDO? zdo = view ? view.GetZDO() : null;
            string name = Utils.GetPrefabName(sync.gameObject);
            if (!prefabs.TryGetValue(name, out SyncedCounts? counts))
            {
                counts = new SyncedCounts();
                prefabs.Add(name, counts);
            }

            Rigidbody? body = sync.GetComponent<Rigidbody>();
            bool hasBody = body;
            bool sleeping = body && body.IsSleeping();
            Floating? floating = sync.GetComponent<Floating>();
            bool hasFloating = floating;
            bool inLiquid = floating && floating.HaveLiquidLevel();
            bool settled = CompatBridge.IsIdleSettled(sync);
            OwnerBucket owner = Bucket(zdo == null ? 0 : zdo.GetOwner());
            foreach (SyncedCounts target in new[] { totals, counts })
            {
                target.Count++;
                target.Owners[(int)owner]++;

                if (hasBody)
                    target.Bodies++;

                if (sleeping)
                    target.Sleeping++;

                if (hasFloating)
                    target.Floating++;

                if (inLiquid)
                    target.InLiquid++;

                if (settled)
                    target.Settled++;
            }
        }

        private static void Synced(List<string> lines)
        {
            var totals = new SyncedCounts();
            var prefabs = new Dictionary<string, SyncedCounts>(StringComparer.Ordinal);
            foreach (ZSyncTransform sync in ZSyncTransform.Instances)
                Tally(sync, totals, prefabs);

            if (totals.Count == 0)
            {
                lines.Add("synced objects: none loaded");
                return;
            }

            (bool Active, int Settled, long Skipped, long Checked)? stats = CompatBridge.IdleSyncStats();
            string idle =
                stats == null ? "not installed"
                : stats.Value.Active
                    ? stats.Value.Settled.ToString(CultureInfo.InvariantCulture)
                        + " settled now, skipped "
                        + stats.Value.Skipped.ToString(CultureInfo.InvariantCulture)
                        + " of "
                        + stats.Value.Checked.ToString(CultureInfo.InvariantCulture)
                        + " checks since start"
                : "inactive on this peer";

            lines.Add(
                "synced objects: "
                    + totals.Count.ToString(CultureInfo.InvariantCulture)
                    + " loaded; owner self "
                    + totals.Owners[(int)OwnerBucket.Self]
                    + ", server "
                    + totals.Owners[(int)OwnerBucket.Server]
                    + ", other "
                    + totals.Owners[(int)OwnerBucket.Other]
                    + ", none "
                    + totals.Owners[(int)OwnerBucket.None]
                    + "; bodies "
                    + totals.Bodies
                    + ", sleeping "
                    + totals.Sleeping
                    + "; floating "
                    + totals.Floating
                    + ", in liquid "
                    + totals.InLiquid
                    + "; idle sync: "
                    + idle
            );

            foreach (
                KeyValuePair<string, SyncedCounts> prefab in prefabs
                    .OrderByDescending(entry => entry.Value.Count)
                    .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                    .Take(PrefabLimit)
            )
            {
                SyncedCounts count = prefab.Value;
                lines.Add(
                    "synced prefab "
                        + prefab.Key
                        + ": "
                        + count.Count
                        + "; owner self/server/other/none "
                        + string.Join("/", count.Owners)
                        + "; sleeping "
                        + count.Sleeping
                        + " of "
                        + count.Bodies
                        + " bodies; in liquid "
                        + count.InLiquid
                        + "; settled "
                        + (stats?.Active == true ? count.Settled.ToString(CultureInfo.InvariantCulture) : "n/a")
                );
            }

            if (prefabs.Count > PrefabLimit)
                lines.Add("  (" + (prefabs.Count - PrefabLimit) + " more prefabs not listed)");
        }

        private static OwnerBucket Bucket(long owner)
        {
            if (owner == 0)
                return OwnerBucket.None;

            if (owner == ZDOMan.GetSessionID())
                return OwnerBucket.Self;

            return ZNet.instance.GetServerPeer()?.m_uid == owner ? OwnerBucket.Server : OwnerBucket.Other;
        }

        private static string Id(ZNetView? view) =>
            view != null && view.GetZDO() != null ? view.GetZDO().m_uid.ToString() : "none";

        private static string Owner(ZNetView? view) =>
            view != null && view.GetZDO() != null ? Owner(view.GetZDO().GetOwner()) : "no network object";

        private static string Owner(long owner) =>
            Bucket(owner) switch
            {
                OwnerBucket.None => "none",
                OwnerBucket.Self => "self",
                OwnerBucket.Server => "server",
                _ => Peer(owner),
            };

        private static string Peer(long owner)
        {
            string id = owner.ToString(CultureInfo.InvariantCulture);
            if (!ZNet.instance.IsServer())
                return id;

            ZNetPeer? peer = ZNet.instance.GetPeer(owner);
            return id + (peer == null ? " (not connected)" : " (" + ReportUpload.NameOf(peer) + ")");
        }

        private static string Zone(Vector3 point)
        {
            Vector2s zone = ZoneSystem.GetZone(point);
            return "(" + zone.x + ", " + zone.y + ")";
        }

        private static string YesNo(bool value) => value ? "yes" : "no";

        private static string Number(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

        private static string Signed(float value) => value.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture);

        internal static string Text(Vector3 value) => value.ToString("0.##", CultureInfo.InvariantCulture);

        // The synced prefab lines print owners in this order
        private enum OwnerBucket
        {
            Self,
            Server,
            Other,
            None,
        }

        private sealed class SyncedCounts
        {
            internal int Count;
            internal readonly int[] Owners = new int[Enum.GetNames(typeof(OwnerBucket)).Length];
            internal int Bodies;
            internal int Sleeping;
            internal int Floating;
            internal int InLiquid;
            internal int Settled;
        }
    }
}
