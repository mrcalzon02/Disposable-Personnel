using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using MGSC;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    internal enum NativeDungeonEntry
    {
        None, Unclassified, ManualRaidLaunch, FloorTransition, SaveLoad, StationVisit
    }

    // This observes how an initialized dungeon was reached. Object matches are
    // process-local correlation only. No value here identifies a durable deployment.
    internal static class NativeMissionObservation
    {
        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private static bool enabled;
        private static MethodInfo readRaid;
        private static FieldInfo raidWorld, missionWorld, spaceState, saveState;
        private static PropertyInfo stationVisit;
        private static object successfulLoad;
        private static RaidObjects activeRaid;
        private static RouteMarker pending;

        internal static NativeDungeonEntry CurrentEntry { get; private set; }

        private struct RaidObjects
        {
            internal readonly object Raid, World;
            internal bool Complete => Raid != null && World != null;

            internal RaidObjects(object raid, object world)
            {
                Raid = raid;
                World = world;
            }

            internal bool Matches(RaidObjects other)
                => Complete && ReferenceEquals(Raid, other.Raid) && ReferenceEquals(World, other.World);
        }

        private sealed class RouteMarker
        {
            internal readonly NativeDungeonEntry Entry;
            internal readonly RaidObjects Expected;
            private readonly long observed = Stopwatch.GetTimestamp();

            internal RouteMarker(NativeDungeonEntry entry, RaidObjects expected)
            {
                Entry = entry;
                Expected = expected;
            }

            internal bool Matches(RaidObjects raid)
                => Stopwatch.GetTimestamp() - observed <= 300L * Stopwatch.Frequency && Expected.Matches(raid);
        }

        internal static void Install()
        {
            if (enabled) return;
            enabled = true;
            var game = typeof(IModContext).Assembly;
            Type raid = game.GetType("MGSC.RaidMetadata");
            Type world = game.GetType("MGSC.GameWorldStructure");
            raidWorld = raid?.GetField("World", PublicInstance);
            stationVisit = raid?.GetProperty("StationVisit", PublicInstance);
            var get = typeof(State).GetMethod("Get", PublicInstance, null, Type.EmptyTypes, null);
            if (world == null || world.IsValueType || raid == null || raid.IsValueType ||
                raidWorld?.FieldType != world || stationVisit?.PropertyType != typeof(bool) ||
                stationVisit.GetGetMethod() == null || stationVisit.GetIndexParameters().Length != 0 ||
                get == null || !get.IsGenericMethodDefinition || get.GetGenericArguments().Length != 1 ||
                get.ReturnType != get.GetGenericArguments()[0])
            {
                Debug.Log("[Disposable Personnel] Mission observation enabled. Raid metadata ABI unavailable.");
                return;
            }
            readRaid = get.MakeGenericMethod(raid);

            var harmony = new Harmony("mrcalzon02.disposablepersonnel.mission-observation");
            var spaceMode = game.GetType("MGSC.SpaceGameMode");
            var mission = game.GetType("MGSC.Mission");
            spaceState = spaceMode?.GetField("_state", PrivateInstance);
            missionWorld = mission?.GetField("WorldStructure", PublicInstance);
            bool launches = spaceState?.FieldType == typeof(State) && missionWorld?.FieldType == world &&
                Patch(harmony, Find(spaceMode, "PrepareRaidScreenOnStartRaid", PrivateInstance, typeof(void),
                    game.GetType("MGSC.SpaceModeFinishedData"), mission, game.GetType("MGSC.Station")),
                    nameof(BeforeManualRaid));

            bool floors = Patch(harmony, Find(game.GetType("MGSC.GameModeStateMachine"), "GoToNextLocation",
                PrivateInstance, typeof(IEnumerator), game.GetType("MGSC.LocationAddress"),
                game.GetType("MGSC.TransitionType")), nameof(BeforeFloor));

            var saveManager = game.GetType("MGSC.SaveManager");
            var result = game.GetType("MGSC.ELoadResult");
            saveState = saveManager?.GetField("_state", PrivateInstance);
            bool loads = false;
            if (saveState?.FieldType == typeof(State) && result?.IsEnum == true && Enum.IsDefined(result, "Success"))
            {
                successfulLoad = Enum.Parse(result, "Success");
                var byRefFlag = typeof(bool).MakeByRefType();
                var load = Find(saveManager, "LoadGame", PublicInstance, result, typeof(int), byRefFlag, typeof(bool),
                    game.GetType("MGSC.DifficultyPreset")) ??
                    Find(saveManager, "LoadGame", PublicInstance, result, typeof(int), byRefFlag, typeof(bool));
                loads = Patch(harmony, load, nameof(BeforeSaveLoad), nameof(AfterSaveLoad));
            }

            Debug.Log("[Disposable Personnel] Mission observation enabled. Manual raid route " + launches +
                ", floor route " + floors + ", save load route " + loads + ".");
        }

        private static MethodInfo Find(Type owner, string name, BindingFlags flags, Type returns, params Type[] parameters)
        {
            if (owner == null || Array.IndexOf(parameters, null) >= 0) return null;
            var method = owner.GetMethod(name, flags, null, parameters, null);
            return method?.ReturnType == returns && !method.ContainsGenericParameters ? method : null;
        }

        private static bool Patch(Harmony harmony, MethodInfo original, string prefix, string postfix = null)
        {
            if (original == null) return false;
            try
            {
                const BindingFlags callbacks = BindingFlags.Static | BindingFlags.NonPublic;
                var type = typeof(NativeMissionObservation);
                harmony.Patch(original, prefix: new HarmonyMethod(type.GetMethod(prefix, callbacks)),
                    postfix: postfix == null ? null : new HarmonyMethod(type.GetMethod(postfix, callbacks)));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void ResetAtMainMenu()
        {
            NativeResultObservation.ClearPending();
            pending = null;
            activeRaid = default;
            CurrentEntry = NativeDungeonEntry.None;
        }

        [Hook(ModHookType.SpaceStarted)]
        public static void SpaceStarted(IModContext context)
        {
            ResetAtMainMenu();
            NativeRaidMarkerTransport.ClearRaid();
        }

        [Hook(ModHookType.DungeonFinished)]
        public static void DungeonFinished(IModContext context)
        {
            // Keep the last native object pair until the follow-up route is known.
            CurrentEntry = NativeDungeonEntry.None;
        }

        private static void BeforeManualRaid(object __instance, object __1)
        {
            ResetAtMainMenu();
            NativeRaidMarkerTransport.ClearRaid();
            if (__1 == null) return;
            try
            {
                var expected = new RaidObjects(ReadRaid((State)spaceState.GetValue(__instance)), missionWorld.GetValue(__1));
                if (expected.Complete) pending = new RouteMarker(NativeDungeonEntry.ManualRaidLaunch, expected);
            }
            catch (Exception) { }
        }

        private static void BeforeFloor()
        {
            pending = activeRaid.Complete ? new RouteMarker(NativeDungeonEntry.FloorTransition, activeRaid) : null;
        }

        private static void BeforeSaveLoad() => ResetAtMainMenu();

        private static void AfterSaveLoad(object __instance, object __result, ref bool __1, bool __runOriginal)
        {
            // Success can include a fallback into space rather than the requested dungeon.
            if (!__runOriginal || __1 || !Equals(successfulLoad, __result)) return;
            try
            {
                var observed = ReadRaid((State)saveState.GetValue(__instance));
                if (observed == null || (bool)stationVisit.GetValue(observed)) return;
                var expected = new RaidObjects(observed, raidWorld.GetValue(observed));
                if (expected.Complete) pending = new RouteMarker(NativeDungeonEntry.SaveLoad, expected);
            }
            catch (Exception) { }
        }

        // Called only after the exact native fresh-dungeon builder has returned Success.
        internal static bool PendingFresh(State state)
        {
            try
            {
                var raid = ReadRaid(state);
                return enabled && pending?.Entry == NativeDungeonEntry.ManualRaidLaunch && raid != null &&
                    !(bool)stationVisit.GetValue(raid) && pending.Matches(new RaidObjects(raid, raidWorld.GetValue(raid)));
            }
            catch (Exception) { return false; }
        }

        private static object ReadRaid(State state) => state == null ? null : readRaid?.Invoke(state, null);

        [Hook(ModHookType.DungeonStarted)]
        public static void DungeonStarted(IModContext context)
        {
            if (!enabled) return;
            NativeResultObservation.ClearPending();
            var route = pending;
            pending = null;
            activeRaid = default;
            var entry = NativeDungeonEntry.Unclassified;
            try
            {
                var raid = ReadRaid(context?.State);
                if (raid != null)
                {
                    if ((bool)stationVisit.GetValue(raid)) entry = NativeDungeonEntry.StationVisit;
                    else
                    {
                        activeRaid = new RaidObjects(raid, raidWorld.GetValue(raid));
                        if (route?.Matches(activeRaid) == true) entry = route.Entry;
                    }
                }
            }
            catch (Exception) { activeRaid = default; }
            CurrentEntry = entry;
            NativeRaidMarkerTransport.DungeonStarted(entry, context?.State);
            NativeOperativeBinding.Start(entry, context?.State, Plugin.TwitchPanel, Plugin.Roles);
            Debug.Log("[Disposable Personnel] Initialized dungeon observation " + entry + ".");
        }
    }
}
