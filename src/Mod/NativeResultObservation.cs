using System;
using System.Reflection;
using System.Diagnostics;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Providers;
using HarmonyLib;
using MGSC;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    // Capture the final dispatch before teardown and correlate it with the
    // exact native objects and terminal processor call. Experimental writes
    // require the same hash-pinned marker and operative adapter to be active.
    internal static class NativeResultObservation
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private static bool installed, recordingAvailable;
        private static FieldInfo reason, deathReason, transition, dispatchState;
        private static PendingTerminal pending;

        private sealed class PendingTerminal
        {
            internal readonly RaidMetadata Raid;
            internal readonly SpaceTime Time;
            internal readonly Mercenary Mercenary;
            internal readonly TwitchMissionScope Scope;
            internal readonly DeploymentRecord Assignment;
            internal readonly string Reason, Death;
            internal readonly bool Dead;
            internal readonly int Turns;
            private readonly long captured = Stopwatch.GetTimestamp();
            internal bool Expired => Stopwatch.GetTimestamp() - captured > 300L * Stopwatch.Frequency;

            internal PendingTerminal(RaidMetadata raid, SpaceTime time, Mercenary mercenary,
                TwitchMissionScope scope, DeploymentRecord assignment, string reason, string death, bool dead)
            {
                Raid = raid; Time = time; Mercenary = mercenary; Scope = scope; Assignment = assignment;
                Reason = reason; Death = death; Dead = dead; Turns = raid.TurnNumber;
            }
        }

        private sealed class Processing
        {
            internal string Description;
            internal PendingTerminal Terminal;
            internal MissionResult Result;
        }

        internal static void ClearPending() => pending = null;
        private static readonly string[] Reasons = { "PlayerDead", "FinishReached", "LeaveStation",
            "LoadLastSave", "MoveNextLocation", "MissionFinished", "ExitToMainMenu", "GameOver" };
        private static readonly string[] ProcessorTypes = {
            "MGSC.MissionFactory", "MGSC.Missions", "MGSC.Stations", "MGSC.Mercenaries",
            "MGSC.MagnumCargo", "MGSC.MagnumProgression", "MGSC.MagnumProjects", "MGSC.StoryTriggers",
            "MGSC.SpaceTime", "MGSC.PopulationDebugData", "MGSC.TravelMetadata", "MGSC.RaidMetadata",
            "MGSC.Statistics", "MGSC.Factions", "MGSC.ItemsPrices", "MGSC.News", "MGSC.FactionCachedData",
            "MGSC.DungeonFinishedData", "MGSC.Difficulty", "MGSC.PerkFactory", "MGSC.SpaceObjects",
            "MGSC.OrbitRing[]", "MGSC.Spaceship", "MGSC.TutorialQueue"
        };

        internal static void Install()
        {
            if (installed) return;
            installed = true;
            var game = typeof(IModContext).Assembly;
            var data = game.GetType("MGSC.DungeonFinishedData");
            reason = data?.GetField("Reason", PublicInstance);
            deathReason = data?.GetField("DeathReason", PublicInstance);
            transition = data?.GetField("TransitionType", PublicInstance);
            if (reason?.FieldType.FullName != "MGSC.GameFinishedReason" ||
                !reason.FieldType.IsEnum || deathReason?.FieldType.IsEnum != true ||
                transition?.FieldType.IsEnum != true)
            {
                Log("Result observation ABI unavailable.");
                return;
            }

            var harmony = new Harmony("mrcalzon02.disposablepersonnel.result-observation");
            bool initial = Patch(harmony, Find(game.GetType("MGSC.DungeonGameMode"), "FinishGame", data),
                nameof(BeforeFinish), null);
            var machine = game.GetType("MGSC.GameModeStateMachine");
            dispatchState = machine?.GetField("_state", PrivateInstance);
            bool final = Patch(harmony, Find(machine, "DungeonFinished", data),
                nameof(BeforeDispatch), null, nameof(EndDispatch));

            MethodInfo processor = null;
            var system = game.GetType("MGSC.MissionSystem");
            if (system != null)
            {
                foreach (var method in system.GetMethods(PublicStatic))
                {
                    if (method.Name != "ProcessFinishedDungeonData" || method.ReturnType != typeof(void) ||
                        method.ContainsGenericParameters) continue;
                    var parameters = method.GetParameters();
                    if (parameters.Length != ProcessorTypes.Length) continue;
                    bool same = true;
                    for (int i = 0; i < parameters.Length; i++)
                        if (parameters[i].ParameterType.FullName != ProcessorTypes[i]) { same = false; break; }
                    if (!same) continue;
                    if (processor != null) { processor = null; break; }
                    processor = method;
                }
            }

            bool processed = Patch(harmony, processor, nameof(BeforeProcess), nameof(AfterProcess));
            recordingAvailable = final && processed && dispatchState?.FieldType == typeof(State);
            Log("Result observation hooks installed. Finish " + initial + ", dispatch " + final +
                ", processing " + processed + ".");
        }

        private static MethodInfo Find(Type owner, string name, Type data)
        {
            var method = owner?.GetMethod(name, PrivateInstance, null, new[] { data }, null);
            return method?.ReturnType == typeof(void) && !method.ContainsGenericParameters ? method : null;
        }

        private static bool Patch(Harmony harmony, MethodInfo original, string prefix, string postfix, string finalizer = null)
        {
            if (original == null) return false;
            const BindingFlags callbacks = BindingFlags.NonPublic | BindingFlags.Static;
            try
            {
                var owner = typeof(NativeResultObservation);
                harmony.Patch(original, prefix: new HarmonyMethod(owner.GetMethod(prefix, callbacks)),
                    postfix: postfix == null ? null : new HarmonyMethod(owner.GetMethod(postfix, callbacks)),
                    finalizer: finalizer == null ? null : new HarmonyMethod(owner.GetMethod(finalizer, callbacks)));
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void BeforeFinish(object __0) => Observe("Finish", __0);
        private static void BeforeDispatch(object __instance, object __0, out PendingTerminal __state)
        {
            __state = pending = null;
            Observe("Dispatch", __0);
            if (!recordingAvailable || !NativeRaidMarkerTransport.Enabled ||
                Environment.GetEnvironmentVariable("DISPOSABLE_PERSONNEL_MISSION_RESULTS") != "1") return;
            try
            {
                var state = (State)dispatchState.GetValue(__instance);
                var raid = state?.Get<RaidMetadata>();
                var time = state?.Get<SpaceTime>();
                var merc = state?.Get<Mercenaries>()?.MercenaryInRaid;
                var binding = state?.Get<DungeonGameMode>()?.GetComponent<NativeOperativeBinding>();
                string outcome = EnumName(reason, __0), death = EnumName(deathReason, __0);
                if (raid == null || raid.StationVisit || time == null || merc == null || binding == null ||
                    NativeTerminalOutcome.Classify(outcome, death, merc.CreatureData.Health.Dead, raid.TurnNumber) == null ||
                    !binding.TryCaptureResult(state, out var scope, out var assignment)) return;
                __state = pending = new PendingTerminal(raid, time, merc, scope, assignment, outcome, death,
                    merc.CreatureData.Health.Dead);
                Log("Terminal assignment captured before native teardown.");
            }
            catch (Exception) { __state = pending = null; }
        }

        private static void EndDispatch(PendingTerminal __state, bool __runOriginal, Exception __exception)
        {
            if ((!__runOriginal || __exception != null) && ReferenceEquals(pending, __state)) pending = null;
        }

        private static void BeforeProcess(Mercenaries __3, SpaceTime __8, RaidMetadata __11, object __17, out Processing __state)
        {
            __state = new Processing { Description = Describe(__17) };
            if (__state.Description != null) Log("Result Processing " + __state.Description + ".");
            var terminal = pending;
            pending = null; // never transfer a terminal ticket to another native processor call
            if (terminal == null) return;
            try
            {
                var merc = __3?.MercenaryInRaid;
                string outcome = EnumName(reason, __17), death = EnumName(deathReason, __17);
                if (terminal.Expired || !ReferenceEquals(terminal.Raid, __11) || !ReferenceEquals(terminal.Time, __8) ||
                    !ReferenceEquals(terminal.Mercenary, merc) || merc == null || __11.StationVisit ||
                    terminal.Reason != outcome || terminal.Death != death || terminal.Turns != __11.TurnNumber ||
                    terminal.Dead != merc.CreatureData.Health.Dead || !terminal.Scope.CanPresent(terminal.Assignment)) return;
                __state.Result = NativeTerminalOutcome.Classify(outcome, death, terminal.Dead, terminal.Turns);
                if (__state.Result != null) __state.Terminal = terminal;
            }
            catch (Exception) { __state.Terminal = null; }
        }

        private static void AfterProcess(Processing __state, bool __runOriginal)
        {
            if (!__runOriginal || __state == null) return;
            if (__state.Description != null) Log("Result Processed " + __state.Description + ".");
            var terminal = __state.Terminal;
            if (terminal == null || __state.Result == null) return;
            try
            {
                var task = terminal.Scope.RecordTerminalAsync(terminal.Assignment, __state.Result);
                _ = task.ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion) Log("Terminal career receipt " + t.Result + ".");
                    else { var ignored = t.Exception; Log("Terminal career receipt unavailable."); }
                }, TaskScheduler.Default);
            }
            catch (Exception) { Log("Terminal career receipt unavailable."); }
        }

        private static string EnumName(FieldInfo field, object data)
            => data == null ? null : Enum.GetName(field.FieldType, field.GetValue(data));

        private static void Observe(string stage, object data)
        {
            string details = Describe(data);
            if (details != null) Log("Result " + stage + " " + details + ".");
        }

        private static string Describe(object data)
        {
            try
            {
                if (data == null) return null;
                string value = Enum.GetName(reason.FieldType, reason.GetValue(data));
                if (Array.IndexOf(Reasons, value) < 0) value = "Unknown";
                // Enum member names are code-defined labels, never player data.
                string death = Enum.GetName(deathReason.FieldType, deathReason.GetValue(data)) ?? "Unknown";
                string move = Enum.GetName(transition.FieldType, transition.GetValue(data)) ?? "Unknown";
                return "reason=" + value + " death=" + death + " transition=" + move;
            }
            catch (Exception) { return null; }
        }

        private static void Log(string value)
        {
            try { Debug.Log("[Disposable Personnel] " + value); }
            catch (Exception) { }
        }
    }
}
