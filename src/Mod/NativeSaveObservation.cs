using System;
using System.Reflection;
using HarmonyLib;
using MGSC;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    // A same-thread trace of the recognized native I/O calls made by one
    // save or load attempt. A trace cannot establish a complete save revision.
    internal static class NativeSaveObservation
    {
        private const BindingFlags NativeMethod = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private const BindingFlags Callback = BindingFlags.NonPublic | BindingFlags.Static;
        private const string LogPrefix = "[Disposable Personnel] ";
        private static bool installed;

        [Flags]
        private enum Sections
        {
            None = 0,
            Session = 1,
            Metadata = 2,
            Space = 4,
            Dungeon = 8,
            Header = 16
        }

        private sealed class Attempt
        {
            internal readonly Attempt Previous;
            internal readonly bool IsSave;
            internal Sections Manual, Autosave, ManualFailures, AutosaveFailures;

            internal Attempt(Attempt previous, bool isSave)
            {
                Previous = previous;
                IsSave = isSave;
            }
        }

        [ThreadStatic] private static Attempt current;

        internal static void Install()
        {
            if (installed) return;
            installed = true;
            var game = typeof(IModContext).Assembly;
            var manager = game.GetType("MGSC.SaveManager");
            var files = game.GetType("MGSC.FileManager");
            var loadResult = game.GetType("MGSC.ELoadResult");
            var harmony = new Harmony("mrcalzon02.disposablepersonnel.save-observation");

            var saveGame = Find(manager, "SaveGame", typeof(void), typeof(bool), typeof(bool), typeof(bool));
            var saveBinary = Find(files, "SaveFile", typeof(void), typeof(string), typeof(byte[]));
            var saveTextWithPath = Find(files, "SaveFile", typeof(void), typeof(string), typeof(string), typeof(bool));
            var saveText = saveTextWithPath ?? Find(files, "SaveFile", typeof(void), typeof(string), typeof(string));
            bool saves = saveGame != null && saveBinary != null && saveText != null &&
                Patch(harmony, saveBinary, finalizer: nameof(AfterSaveFile)) &&
                Patch(harmony, saveText, finalizer: saveTextWithPath == null ? nameof(AfterSaveFile) : nameof(AfterSaveTextWithPath)) &&
                Patch(harmony, saveGame, prefix: nameof(BeginSave), finalizer: nameof(EndAttempt));

            var difficulty = game.GetType("MGSC.DifficultyPreset");
            var fallbackParameter = typeof(bool).MakeByRefType();
            var loadGame = (difficulty == null ? null : Find(manager, "LoadGame", loadResult, typeof(int),
                fallbackParameter, typeof(bool), difficulty)) ??
                Find(manager, "LoadGame", loadResult, typeof(int), fallbackParameter, typeof(bool));
            var loadBinaryWithPath = Find(files, "LoadFile", typeof(byte[]), typeof(string), typeof(bool));
            var loadTextWithPath = Find(files, "LoadTextFile", typeof(string), typeof(string), typeof(bool));
            var loadBinary = loadBinaryWithPath ?? Find(files, "LoadFile", typeof(byte[]), typeof(string));
            var loadText = loadTextWithPath ?? Find(files, "LoadTextFile", typeof(string), typeof(string));
            bool loads = loadResult?.IsEnum == true && loadGame != null && loadBinary != null && loadText != null &&
                Patch(harmony, loadBinary, postfix: loadBinaryWithPath == null ? nameof(AfterLoadBinary) : nameof(AfterLoadBinaryWithPath)) &&
                Patch(harmony, loadText, postfix: loadTextWithPath == null ? nameof(AfterLoadText) : nameof(AfterLoadTextWithPath)) &&
                Patch(harmony, loadGame, prefix: nameof(BeginLoad), finalizer: nameof(EndAttempt));

            Log("Save observation hooks installed. Write scope " + saves + ", read scope " + loads + ".");
        }

        private static MethodInfo Find(Type owner, string name, Type result, params Type[] parameters)
        {
            var method = owner?.GetMethod(name, NativeMethod, null, parameters, null);
            return method != null && method.ReturnType == result && !method.ContainsGenericParameters ? method : null;
        }

        private static bool Patch(Harmony harmony, MethodInfo original,
            string prefix = null, string postfix = null, string finalizer = null)
        {
            HarmonyMethod Method(string name) => name == null ? null :
                new HarmonyMethod(typeof(NativeSaveObservation).GetMethod(name, Callback));
            try
            {
                harmony.Patch(original, prefix: Method(prefix), postfix: Method(postfix), finalizer: Method(finalizer));
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void BeginSave(out Attempt __state) => __state = current = new Attempt(current, true);

        private static void BeginLoad(out Attempt __state) => __state = current = new Attempt(current, false);

        private static void EndAttempt(Attempt __state, Exception __exception)
        {
            if (__state == null) return;
            current = __state.Previous;
            if (__state.IsSave)
                Log("Save attempt observed writes. Manual " + __state.Manual + ", autosave " + __state.Autosave +
                    ". Write call exceptions. Manual " + __state.ManualFailures + ", autosave " + __state.AutosaveFailures +
                    ". Manager exception observed " + (__exception != null) + ".");
            else
                Log("Load attempt observed nonempty reads. Manual " + __state.Manual + ", autosave " + __state.Autosave +
                    ". Manager exception observed " + (__exception != null) + ".");
        }

        private static void AfterSaveFile(string __0, bool __runOriginal, Exception __exception)
        {
            var attempt = current;
            if (!__runOriginal || attempt == null || !attempt.IsSave) return;
            var section = Classify(__0, out bool autosave);
            if (__exception == null) RecordSection(attempt, section, autosave);
            else if (autosave) attempt.AutosaveFailures |= section;
            else attempt.ManualFailures |= section;
        }

        private static void AfterSaveTextWithPath(string __0, bool __2, bool __runOriginal, Exception __exception)
        {
            if (__2) AfterSaveFile(__0, __runOriginal, __exception);
        }

        private static void AfterLoadBinary(string __0, bool __runOriginal, byte[] __result)
        {
            if (__runOriginal && __result?.Length > 0) RecordRead(__0);
        }

        private static void AfterLoadText(string __0, bool __runOriginal, string __result)
        {
            if (__runOriginal && __result?.Length > 0) RecordRead(__0);
        }

        private static void AfterLoadBinaryWithPath(string __0, bool __1, bool __runOriginal, byte[] __result)
        {
            if (__1) AfterLoadBinary(__0, __runOriginal, __result);
        }

        private static void AfterLoadTextWithPath(string __0, bool __1, bool __runOriginal, string __result)
        {
            if (__1) AfterLoadText(__0, __runOriginal, __result);
        }

        private static void RecordRead(string filename)
        {
            var attempt = current;
            if (attempt == null || attempt.IsSave) return;
            var section = Classify(filename, out bool autosave);
            RecordSection(attempt, section, autosave);
        }

        private static void RecordSection(Attempt attempt, Sections section, bool autosave)
        {
            if (autosave) attempt.Autosave |= section;
            else attempt.Manual |= section;
        }

        private static Sections Classify(string filename, out bool autosave)
        {
            autosave = filename?.StartsWith("autosave_slot_", StringComparison.Ordinal) == true;
            if (!autosave && filename?.StartsWith("slot_", StringComparison.Ordinal) != true) return Sections.None;

            int slotStart = autosave ? "autosave_slot_".Length : "slot_".Length;
            int end = slotStart;
            while (end < filename.Length && filename[end] >= '0' && filename[end] <= '9') end++;
            if (end == slotStart || end == filename.Length || filename[end] != '_') return Sections.None;

            string section = filename.Substring(end + 1);
            switch (section)
            {
                case "session.dat": return Sections.Session;
                case "metadata.dat": return Sections.Metadata;
                case "header.dat": return Sections.Header;
                case "space.dat": return Sections.Space;
                default:
                    if (section.Length > "dung_.dat".Length && section.StartsWith("dung_", StringComparison.Ordinal) &&
                        section.EndsWith(".dat", StringComparison.Ordinal) && !section.EndsWith("_decals.dat", StringComparison.Ordinal) &&
                        section.IndexOf('/') < 0 && section.IndexOf('\\') < 0)
                        return Sections.Dungeon;
                    return Sections.None;
            }
        }

        private static void Log(string message)
        {
            try { Debug.Log(LogPrefix + message); }
            catch (Exception) { }
        }
    }
}
