using System;
using System.Reflection;
using HarmonyLib;
using MGSC;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    // Opt-in observation only. Capture the initial and final native reason,
    // plus successful mission processing. Never convert these labels alone
    // into career receipts: death/abort and save/floor routes need correlation.
    internal static class NativeResultObservation
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private static bool installed;
        private static FieldInfo reason, deathReason, transition;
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
            bool final = Patch(harmony, Find(game.GetType("MGSC.GameModeStateMachine"), "DungeonFinished", data),
                nameof(BeforeDispatch), null);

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
            Log("Result observation hooks installed. Finish " + initial + ", dispatch " + final +
                ", processing " + processed + ".");
        }

        private static MethodInfo Find(Type owner, string name, Type data)
        {
            var method = owner?.GetMethod(name, PrivateInstance, null, new[] { data }, null);
            return method?.ReturnType == typeof(void) && !method.ContainsGenericParameters ? method : null;
        }

        private static bool Patch(Harmony harmony, MethodInfo original, string prefix, string postfix)
        {
            if (original == null) return false;
            const BindingFlags callbacks = BindingFlags.NonPublic | BindingFlags.Static;
            try
            {
                var owner = typeof(NativeResultObservation);
                harmony.Patch(original, prefix: new HarmonyMethod(owner.GetMethod(prefix, callbacks)),
                    postfix: postfix == null ? null : new HarmonyMethod(owner.GetMethod(postfix, callbacks)));
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void BeforeFinish(object __0) => Observe("Finish", __0);
        private static void BeforeDispatch(object __0) => Observe("Dispatch", __0);

        private static void BeforeProcess(object __17, out string __state)
        {
            __state = Describe(__17);
            if (__state != null) Log("Result Processing " + __state + ".");
        }

        private static void AfterProcess(string __state, bool __runOriginal)
        {
            if (__runOriginal && __state != null) Log("Result Processed " + __state + ".");
        }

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
