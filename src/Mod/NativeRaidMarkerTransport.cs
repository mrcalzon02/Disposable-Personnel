using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using DisposablePersonnel.Core;
using HarmonyLib;
using MGSC;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    // Experimental, hash-pinned native save adapter. No standalone file writes,
    // no sidecar matching by slot, no actor mutation and no database assignment.
    // Enable only on a disposable campaign. Unknown builds remain untouched.
    internal static class NativeRaidMarkerTransport
    {
        private const string AuditedAssembly = "d72cd91f98de4d6cce8ee420ac1a906d89e68ba0cb164694d266b56f46339ebe";
        private const string Owner = "mrcalzon02.disposablepersonnel.raid-markers";
        private const BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static bool enabled, attempted;
        private static FieldInfo stateField, builderState;
        private static object success, missingDungeon, creationSuccess;
        internal static bool Enabled => enabled;
        private static object campaignObject, activeRaid, activeWorld;
        private static Guid campaign;
        private static RaidIdentityMarker active;
        private static RaidIdentityMarker restored;

        [ThreadStatic] private static SaveAttempt saving;
        [ThreadStatic] private static LoadAttempt loading;
        [ThreadStatic] private static DungeonAttempt dungeon;

        private sealed class SaveAttempt
        {
            internal readonly SaveAttempt Previous;
            internal string SessionFile, DungeonFile, SessionMarker, DungeonMarker;
            internal bool SessionStamped, DungeonStamped;
            internal SaveAttempt(SaveAttempt previous) { Previous = previous; }
        }

        private sealed class LoadAttempt
        {
            internal readonly LoadAttempt Previous;
            internal string SessionFile, SessionMarker, DungeonMarker;
            internal int Slot;
            internal bool Autosave, SessionRead, DungeonRead;
            internal LoadAttempt(LoadAttempt previous) { Previous = previous; }
        }

        private sealed class DungeonAttempt
        {
            internal readonly DungeonAttempt Previous;
            internal string File, Marker;
            internal bool Read;
            internal DungeonAttempt(DungeonAttempt previous) { Previous = previous; }
        }

        internal static void Install()
        {
            if (attempted) return;
            attempted = true;
            try
            {
                var game = typeof(IModContext).Assembly;
                using (var stream = File.OpenRead(game.Location))
                using (var hash = SHA256.Create())
                    if (!StringComparer.OrdinalIgnoreCase.Equals(
                        BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", ""), AuditedAssembly))
                    { Log("Raid markers unavailable on this assembly revision."); return; }

                var manager = game.GetType("MGSC.SaveManager");
                var files = game.GetType("MGSC.FileManager");
                var result = game.GetType("MGSC.ELoadResult");
                var difficulty = game.GetType("MGSC.DifficultyPreset");
                var map = game.GetType("MGSC.InputMapData");
                stateField = manager?.GetField("_state", PrivateInstance);
                if (stateField?.FieldType != typeof(State) || result?.IsEnum != true ||
                    !Enum.IsDefined(result, "Success") || !Enum.IsDefined(result, "DungeonFileNotExists")) return;
                success = Enum.Parse(result, "Success");
                missingDungeon = Enum.Parse(result, "DungeonFileNotExists");

                var save = Find(manager, "SaveGame", typeof(void), typeof(bool), typeof(bool), typeof(bool));
                var load = Find(manager, "LoadGame", result, typeof(int), typeof(bool).MakeByRefType(), typeof(bool), difficulty);
                var loadDungeon = Find(manager, "LoadDungeon", result, typeof(string), map);
                var write = Find(files, "SaveFile", typeof(void), typeof(string), typeof(string), typeof(bool));
                var read = Find(files, "LoadTextFile", typeof(string), typeof(string), typeof(bool));
                if (save == null || load == null || loadDungeon == null || write == null || read == null ||
                    save.GetParameters()[1].Name != "isAutoSave" || save.GetParameters()[2].Name != "isReport" ||
                    load.GetParameters()[1].Name != "fallbackFromDungeon" || !load.GetParameters()[1].IsOut ||
                    load.GetParameters()[2].Name != "isAutoSave" ||
                    write.GetParameters()[2].Name != "applyPersistentDataPath" ||
                    read.GetParameters()[1].Name != "applyPersistentDataPath") return;

                // Same-hash DungeonBuilder audit: the generation overload spawns the
                // player and returns Success before DungeonGameMode.Run's first autosave.
                var builder = game.GetType("MGSC.DungeonBuilder");
                var creation = game.GetType("MGSC.DungeonCreationResult");
                builderState = builder?.GetField("_state", PrivateInstance);
                var create = Find(builder, "Create", creation, map);
                if (builderState?.FieldType != typeof(State) || creation?.IsEnum != true ||
                    !Enum.IsDefined(creation, "Success") || create == null) return;
                creationSuccess = Enum.Parse(creation, "Success");

                var harmony = new Harmony(Owner);
                // A partial installation cannot alter anything: every callback checks enabled.
                Patch(harmony, save, nameof(BeginSave), null, nameof(EndSave));
                Patch(harmony, load, nameof(BeginLoad), null, nameof(EndLoad));
                Patch(harmony, loadDungeon, nameof(BeginDungeonLoad), null, nameof(EndDungeonLoad));
                Patch(harmony, write, nameof(BeforeWrite), null, null);
                Patch(harmony, read, null, nameof(AfterRead), null);
                Patch(harmony, create, null, nameof(AfterFreshBuild), null);
                enabled = true;
                Log("Experimental raid marker transport enabled.");
            }
            catch (Exception) { Log("Raid marker transport unavailable."); }
        }

        private static MethodInfo Find(Type owner, string name, Type result, params Type[] parameters)
        {
            if (owner == null || Array.IndexOf(parameters, null) >= 0) return null;
            var method = owner.GetMethod(name, PublicInstance, null, parameters, null);
            return method?.ReturnType == result && !method.ContainsGenericParameters ? method : null;
        }

        private static void Patch(Harmony harmony, MethodInfo original, string prefix, string postfix, string finalizer)
        {
            HarmonyMethod Callback(string name) => name == null ? null : new HarmonyMethod(
                typeof(NativeRaidMarkerTransport).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));
            harmony.Patch(original, prefix: Callback(prefix), postfix: Callback(postfix), finalizer: Callback(finalizer));
        }

        private static State StateOf(object manager) => (State)stateField.GetValue(manager);
        private static string Prefix(int slot, bool autosave) => (autosave ? "autosave_" : "") + "slot_" +
            slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + "_";

        private static bool CurrentCampaign(State state) => campaign != Guid.Empty &&
            ReferenceEquals(campaignObject, state?.Get<SpaceTime>());
        private static bool CurrentRaid(State state)
        {
            var raid = state?.Get<RaidMetadata>();
            return active != null && CurrentCampaign(state) && raid != null && !raid.StationVisit &&
                ReferenceEquals(activeRaid, raid) && ReferenceEquals(activeWorld, raid.World);
        }

        internal static void ClearCampaign()
        {
            campaign = Guid.Empty; campaignObject = null;
            ClearRaid();
        }

        internal static void ClearRaid()
        {
            active = null; restored = null; activeRaid = null; activeWorld = null;
        }

        private static void Adopt(State state, RaidIdentityMarker marker)
        {
            var time = state?.Get<SpaceTime>();
            var raid = state?.Get<RaidMetadata>();
            if (time == null || raid == null || raid.StationVisit || raid.World == null || marker == null)
            { ClearRaid(); return; }
            campaign = marker.CampaignId; campaignObject = time;
            active = marker; activeRaid = raid; activeWorld = raid.World;
        }

        internal static RaidIdentityMarker CurrentMarker(State state)
        {
            try { return enabled && CurrentRaid(state) ? active : null; }
            catch (Exception) { return null; }
        }

        private static void AfterFreshBuild(object __instance, object __result, bool __runOriginal)
        {
            if (!enabled || !__runOriginal || !Equals(creationSuccess, __result) || loading != null || dungeon != null) return;
            try
            {
                var state = (State)builderState.GetValue(__instance);
                if (!NativeMissionObservation.PendingFresh(state)) return;
                var player = state.Get<Creatures>()?.Player;
                var mercenary = state.Get<Mercenaries>()?.MercenaryInRaid;
                var raid = state.Get<RaidMetadata>();
                var time = state.Get<SpaceTime>();
                if (player == null || mercenary == null || !ReferenceEquals(player.Mercenary, mercenary) ||
                    !player.CreatureData.Health.Alive || player.MutatedQuasimorph || player.ChangedMercenary ||
                    raid == null || raid.StationVisit || raid.World == null || time == null) return;
                if (CurrentRaid(state)) return; // duplicate construction must not change the ID
                if (!CurrentCampaign(state)) { campaign = Guid.NewGuid(); campaignObject = time; }
                Adopt(state, RaidIdentityMarker.CreateFresh(campaign));
                restored = null;
                if (CurrentRaid(state)) Log("Fresh raid marker allocated before initial save.");
            }
            catch (Exception) { ClearRaid(); }
        }

        internal static void DungeonStarted(NativeDungeonEntry entry, State state)
        {
            if (!enabled) return;
            try
            {
                if (entry == NativeDungeonEntry.ManualRaidLaunch)
                {
                    // Never allocate late: if construction did not establish a marker,
                    // an earlier native save cannot safely be associated with this raid.
                    if (!CurrentRaid(state)) ClearRaid();
                    else Log("Fresh raid marker retained at dungeon entry.");
                }
                else if (entry == NativeDungeonEntry.SaveLoad)
                {
                    var marker = restored;
                    restored = null;
                    if (marker == null || !CurrentRaid(state) || marker.RaidId != active.RaidId ||
                        marker.CampaignId != active.CampaignId) ClearRaid();
                    else Log("Loaded raid marker retained at dungeon entry.");
                }
                else if (entry != NativeDungeonEntry.FloorTransition || !CurrentRaid(state)) ClearRaid();
                else Log("Raid marker retained across floor transition.");
            }
            catch (Exception) { ClearCampaign(); }
        }

        private static void BeginSave(object __instance, bool __1, bool __2, out SaveAttempt __state)
        {
            __state = null;
            if (!enabled) return;
            var attempt = new SaveAttempt(saving);
            __state = saving = attempt;
            if (attempt.Previous != null || __2 || loading != null) return;
            try
            {
                var state = StateOf(__instance);
                int slot = state.Get<SavedGameMetadata>().Slot;
                if (slot < 0 || !CurrentCampaign(state)) return;
                string prefix = Prefix(slot, __1);
                if (state.Get<DungeonGameMode>() != null)
                {
                    if (!CurrentRaid(state)) return;
                    string location = state.Get<LocationMetadata>().LocationId;
                    if (string.IsNullOrEmpty(location)) return;
                    attempt.DungeonFile = prefix + "dung_" + location + ".dat";
                    attempt.DungeonMarker = active.Encode();
                    attempt.SessionMarker = attempt.DungeonMarker;
                }
                else attempt.SessionMarker = NativeRaidEnvelope.Campaign(campaign);
                attempt.SessionFile = prefix + "session.dat";
            }
            catch (Exception) { attempt.SessionFile = attempt.DungeonFile = null; }
        }

        private static void BeforeWrite(string __0, ref string __1, bool __2)
        {
            if (!enabled || !__2 || saving == null || saving.Previous != null) return;
            var attempt = saving;
            try
            {
                if (__0 == attempt.DungeonFile && attempt.DungeonMarker != null && !attempt.DungeonStamped)
                {
                    string stamped = NativeRaidEnvelope.Stamp(__1, attempt.DungeonMarker);
                    if (stamped == null) { attempt.SessionFile = null; return; }
                    __1 = stamped; attempt.DungeonStamped = true;
                }
                else if (__0 == attempt.SessionFile && attempt.SessionMarker != null && !attempt.SessionStamped &&
                    (attempt.DungeonFile == null || attempt.DungeonStamped))
                {
                    string stamped = NativeRaidEnvelope.Stamp(__1, attempt.SessionMarker);
                    if (stamped != null) { __1 = stamped; attempt.SessionStamped = true; }
                }
            }
            catch (Exception) { attempt.SessionFile = attempt.DungeonFile = null; }
        }

        private static void EndSave(SaveAttempt __state, bool __runOriginal, Exception __exception)
        {
            if (__state == null) return;
            saving = __state.Previous;
            // These are attempted insertions, not proof of durable native writes.
            if (__runOriginal && __exception == null && __state.SessionStamped)
                Log(__state.DungeonStamped ? "Raid marker pair supplied to native save." : "Campaign marker supplied to native save.");
        }

        private static void BeginLoad(int __0, bool __2, out LoadAttempt __state)
        {
            __state = null;
            if (!enabled) return;
            ClearCampaign();
            var attempt = new LoadAttempt(loading) { Slot = __0, Autosave = __2 };
            __state = loading = attempt;
            if (__0 >= 0 && attempt.Previous == null) attempt.SessionFile = Prefix(__0, __2) + "session.dat";
        }

        private static void BeginDungeonLoad(object __instance, string __0, out DungeonAttempt __state)
        {
            __state = null;
            if (!enabled) return;
            var attempt = new DungeonAttempt(dungeon);
            __state = dungeon = attempt;
            if (attempt.Previous != null || string.IsNullOrEmpty(__0)) return;
            try
            {
                var metadata = StateOf(__instance).Get<SavedGameMetadata>();
                if (metadata == null || metadata.Slot < 0) return;
                int slot = metadata.Slot;
                bool autosave = metadata.IsAutoSave;
                if (loading != null && (loading.Previous != null || slot != loading.Slot || autosave != loading.Autosave)) return;
                attempt.File = Prefix(slot, autosave) + "dung_" + __0 + ".dat";
            }
            catch (Exception) { }
        }

        private static void AfterRead(string __0, bool __1, string __result, bool __runOriginal)
        {
            if (!enabled || !__1 || !__runOriginal) return;
            try
            {
                if (dungeon != null && dungeon.File != null && __0 == dungeon.File)
                {
                    dungeon.Marker = dungeon.Read ? null : NativeRaidEnvelope.Read(__result);
                    dungeon.Read = true;
                }
                else if (loading != null && loading.SessionFile != null && __0 == loading.SessionFile)
                {
                    loading.SessionMarker = loading.SessionRead ? null : NativeRaidEnvelope.Read(__result);
                    loading.SessionRead = true;
                }
            }
            catch (Exception) { if (dungeon != null) dungeon.Marker = null; if (loading != null) loading.SessionMarker = null; }
        }

        private static void EndDungeonLoad(object __instance, DungeonAttempt __state, object __result,
            bool __runOriginal, Exception __exception)
        {
            if (__state == null) return;
            dungeon = __state.Previous;
            try
            {
                bool succeeded = __runOriginal && __exception == null && Equals(success, __result);
                if (loading != null)
                {
                    loading.DungeonMarker = loading.DungeonRead || !succeeded ? null : __state.Marker;
                    loading.DungeonRead = true;
                    return;
                }
                // A genuinely missing floor can be generated by the game. It is
                // not a resume and does not authorize a new raid.
                if (__runOriginal && __exception == null && Equals(missingDungeon, __result) &&
                    __state.Marker == null) return;
                if (!succeeded || !CurrentRaid(StateOf(__instance)) ||
                    RaidIdentityMarker.Match(active.Encode(), __state.Marker) == null)
                { ClearRaid(); Log("Floor load did not establish the active raid marker."); }
                else Log("Loaded floor matches active raid marker.");
            }
            catch (Exception) { ClearRaid(); if (loading != null) loading.DungeonMarker = null; }
        }

        private static void EndLoad(object __instance, LoadAttempt __state, ref bool __1, object __result,
            bool __runOriginal, Exception __exception)
        {
            if (__state == null) return;
            loading = __state.Previous;
            ClearCampaign();
            if (loading != null || !__runOriginal || __exception != null || __1 || !Equals(success, __result)) return;
            try
            {
                var state = StateOf(__instance);
                if (state.Get<DungeonGameMode>() != null)
                {
                    if (RaidIdentityMarker.Match(__state.SessionMarker, __state.DungeonMarker) == null ||
                        !RaidIdentityMarker.TryRead(__state.SessionMarker, out var marker))
                    { Log("Loaded raid marker pair missing or mismatched."); return; }
                    Adopt(state, marker);
                    if (CurrentRaid(state)) { restored = marker; Log("Loaded raid marker pair matched."); }
                }
                else if (NativeRaidEnvelope.TryCampaign(__state.SessionMarker, out var id))
                {
                    var time = state.Get<SpaceTime>();
                    if (time != null) { campaign = id; campaignObject = time; Log("Loaded campaign marker."); }
                }
            }
            catch (Exception) { ClearCampaign(); }
        }

        private static void Log(string message)
        {
            try { Debug.Log("[Disposable Personnel] " + message); }
            catch (Exception) { }
        }
    }
}
