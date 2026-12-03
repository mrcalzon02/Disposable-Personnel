using System;
using System.Reflection;
using DisposablePersonnel.Persistence;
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
        private static bool captureEnabled;
        private static bool canCaptureSaves;
        private static object nativeLoadSuccess;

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
            internal readonly NativeSaveCandidateReporter Capture;
            internal Sections Manual, Autosave, ManualFailures, AutosaveFailures;

            internal Attempt(Attempt previous, bool isSave, bool capture, int? requestedSlot, bool requestedAutosave)
            {
                Previous = previous;
                IsSave = isSave;
                // Nested manager calls make the outer attempt's inputs incomplete.
                previous?.Capture?.Reject();
                if (capture) Capture = NativeSaveCandidateReporter.Begin(isSave, requestedSlot, requestedAutosave);
            }
        }

        [ThreadStatic] private static Attempt current;

        internal static void Install()
        {
            if (installed) return;
            installed = true;
            captureEnabled = Environment.GetEnvironmentVariable("DISPOSABLE_PERSONNEL_MISSION_PROBE") == "1" &&
                Environment.GetEnvironmentVariable("DISPOSABLE_PERSONNEL_SAVE_CAPTURE") == "1";
            var game = typeof(IModContext).Assembly;
            var manager = game.GetType("MGSC.SaveManager");
            var files = game.GetType("MGSC.FileManager");
            var loadResult = game.GetType("MGSC.ELoadResult");
            var harmony = new Harmony("mrcalzon02.disposablepersonnel.save-observation");

            var saveGame = Find(manager, "SaveGame", typeof(void), typeof(bool), typeof(bool), typeof(bool));
            var saveBinary = Find(files, "SaveFile", typeof(void), typeof(string), typeof(byte[]));
            var saveTextWithPath = Find(files, "SaveFile", typeof(void), typeof(string), typeof(string), typeof(bool));
            var saveText = saveTextWithPath ?? Find(files, "SaveFile", typeof(void), typeof(string), typeof(string));
            var saveParameters = saveGame?.GetParameters();
            canCaptureSaves = captureEnabled && saveParameters != null &&
                saveParameters[1].Name == "isAutoSave" && saveParameters[2].Name == "isReport" &&
                (saveTextWithPath == null || saveTextWithPath.GetParameters()[2].Name == "applyPersistentDataPath");
            bool saves = saveGame != null && saveBinary != null && saveText != null &&
                Patch(harmony, saveBinary, finalizer: nameof(AfterSaveBinary)) &&
                Patch(harmony, saveText, finalizer: saveTextWithPath == null ? nameof(AfterSaveText) : nameof(AfterSaveTextWithPath)) &&
                Patch(harmony, saveGame, prefix: nameof(BeginSave), finalizer: nameof(EndSave));

            var difficulty = game.GetType("MGSC.DifficultyPreset");
            var fallbackParameter = typeof(bool).MakeByRefType();
            var loadGame = (difficulty == null ? null : Find(manager, "LoadGame", loadResult, typeof(int),
                fallbackParameter, typeof(bool), difficulty)) ??
                Find(manager, "LoadGame", loadResult, typeof(int), fallbackParameter, typeof(bool));
            var loadBinaryWithPath = Find(files, "LoadFile", typeof(byte[]), typeof(string), typeof(bool));
            var loadTextWithPath = Find(files, "LoadTextFile", typeof(string), typeof(string), typeof(bool));
            var loadBinary = loadBinaryWithPath ?? Find(files, "LoadFile", typeof(byte[]), typeof(string));
            var loadText = loadTextWithPath ?? Find(files, "LoadTextFile", typeof(string), typeof(string));
            var loadParameters = loadGame?.GetParameters();
            if (captureEnabled && loadParameters != null && loadParameters[0].Name == "slot" &&
                loadParameters[1].IsOut && loadParameters[1].Name == "fallbackFromDungeon" && loadParameters[2].Name == "isAutoSave" &&
                (loadBinaryWithPath == null || loadBinaryWithPath.GetParameters()[1].Name == "applyPersistentDataPath") &&
                (loadTextWithPath == null || loadTextWithPath.GetParameters()[1].Name == "applyPersistentDataPath") && loadResult?.IsEnum == true &&
                Enum.IsDefined(loadResult, "Success"))
                nativeLoadSuccess = Enum.Parse(loadResult, "Success");
            bool loads = loadResult?.IsEnum == true && loadGame != null && loadBinary != null && loadText != null &&
                Patch(harmony, loadBinary, finalizer: loadBinaryWithPath == null ? nameof(AfterLoadBinary) : nameof(AfterLoadBinaryWithPath)) &&
                Patch(harmony, loadText, finalizer: loadTextWithPath == null ? nameof(AfterLoadText) : nameof(AfterLoadTextWithPath)) &&
                Patch(harmony, loadGame, prefix: nameof(BeginLoad), finalizer: nativeLoadSuccess == null ? nameof(EndLoadDiagnostic) : nameof(EndLoadCapture));

            Log("Save observation hooks installed. Write scope " + saves + ", read scope " + loads + ".");
            if (captureEnabled) Log("Save candidate capture enabled. Write scope " + (saves && canCaptureSaves) +
                ", read scope " + (loads && nativeLoadSuccess != null) + ".");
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

        private static void BeginSave(bool __1, bool __2, out Attempt __state)
        {
            bool capture = canCaptureSaves && !__2;
            if (captureEnabled && !capture) NativeSaveCandidateReporter.InvalidateSaveComparison();
            __state = current = new Attempt(current, true, capture, null, __1);
        }

        private static void BeginLoad(int __0, bool __2, out Attempt __state)
            => __state = current = new Attempt(current, false, nativeLoadSuccess != null, __0, __2);

        private static void EndSave(Attempt __state, bool __runOriginal, Exception __exception)
            => FinishAttempt(__state, __exception, __runOriginal && __exception == null);

        private static void EndLoadDiagnostic(Attempt __state, Exception __exception)
            => FinishAttempt(__state, __exception, false);

        private static void EndLoadCapture(Attempt __state, bool __runOriginal, Exception __exception, object __result, ref bool __1)
            => FinishAttempt(__state, __exception, __runOriginal && __exception == null && Equals(nativeLoadSuccess, __result) && !__1);

        private static void FinishAttempt(Attempt attempt, Exception exception, bool nativeCallSucceeded)
        {
            if (attempt == null) return;
            current = attempt.Previous;
            if (attempt.IsSave)
                Log("Save attempt observed writes. Manual " + attempt.Manual + ", autosave " + attempt.Autosave +
                    ". Write call exceptions. Manual " + attempt.ManualFailures + ", autosave " + attempt.AutosaveFailures +
                    ". Manager exception observed " + (exception != null) + ".");
            else
                Log("Load attempt observed nonempty reads. Manual " + attempt.Manual + ", autosave " + attempt.Autosave +
                    ". Manager exception observed " + (exception != null) + ".");
            attempt.Capture?.Complete(nativeCallSucceeded);
        }

        private static void AfterSaveBinary(string __0, byte[] __1, bool __runOriginal, Exception __exception)
            => ObserveWrite(__0, __1, null, true, __runOriginal, true, __exception);

        private static void AfterSaveText(string __0, string __1, bool __runOriginal, Exception __exception)
            => ObserveWrite(__0, null, __1, false, __runOriginal, true, __exception);

        private static void AfterSaveTextWithPath(string __0, string __1, bool __2, bool __runOriginal, Exception __exception)
            => ObserveWrite(__0, null, __1, false, __runOriginal, __2, __exception);

        private static void ObserveWrite(string filename, byte[] binary, string text,
            bool isBinary, bool ranOriginal, bool persistent, Exception exception)
        {
            var attempt = current;
            if (attempt == null || !attempt.IsSave) return;
            var section = Classify(filename, out bool autosave, out int slot);
            if (section == Sections.None) return;
            if (!ranOriginal || !persistent || exception != null) attempt.Capture?.Reject();
            if (!ranOriginal || !persistent) return;
            if (exception == null)
            {
                RecordSection(attempt, section, autosave);
                CaptureSection(attempt.Capture, section, slot, autosave, binary, text, isBinary);
            }
            else if (autosave) attempt.AutosaveFailures |= section;
            else attempt.ManualFailures |= section;
        }

        private static void AfterLoadBinary(string __0, bool __runOriginal, byte[] __result, Exception __exception)
            => ObserveRead(__0, __result, null, true, __runOriginal, true, __exception);

        private static void AfterLoadText(string __0, bool __runOriginal, string __result, Exception __exception)
            => ObserveRead(__0, null, __result, false, __runOriginal, true, __exception);

        private static void AfterLoadBinaryWithPath(string __0, bool __1, bool __runOriginal, byte[] __result, Exception __exception)
            => ObserveRead(__0, __result, null, true, __runOriginal, __1, __exception);

        private static void AfterLoadTextWithPath(string __0, bool __1, bool __runOriginal, string __result, Exception __exception)
            => ObserveRead(__0, null, __result, false, __runOriginal, __1, __exception);

        private static void ObserveRead(string filename, byte[] binary, string text,
            bool isBinary, bool ranOriginal, bool persistent, Exception exception)
        {
            var attempt = current;
            if (attempt == null || attempt.IsSave) return;
            var section = Classify(filename, out bool autosave, out int slot);
            if (section == Sections.None) return;
            if (!ranOriginal || !persistent || exception != null || !(isBinary ? binary?.Length > 0 : text?.Length > 0))
            {
                attempt.Capture?.Reject();
                return;
            }
            RecordSection(attempt, section, autosave);
            CaptureSection(attempt.Capture, section, slot, autosave, binary, text, isBinary);
        }

        private static void RecordSection(Attempt attempt, Sections section, bool autosave)
        {
            if (autosave) attempt.Autosave |= section;
            else attempt.Manual |= section;
        }

        private static void CaptureSection(NativeSaveCandidateReporter capture, Sections section, int slot, bool autosave,
            byte[] binary, string text, bool isBinary)
        {
            if (capture == null) return;
            try
            {
                CapturedSaveSection captured;
                switch (section)
                {
                    case Sections.Session: captured = CapturedSaveSection.Session; break;
                    case Sections.Metadata: captured = CapturedSaveSection.Metadata; break;
                    case Sections.Space: captured = CapturedSaveSection.Space; break;
                    case Sections.Dungeon: captured = CapturedSaveSection.Dungeon; break;
                    case Sections.Header: captured = CapturedSaveSection.Header; break;
                    default: capture.Reject(); return;
                }
                if (isBinary) capture.AddBinary(captured, slot, autosave, binary);
                else capture.AddText(captured, slot, autosave, text);
            }
            catch (Exception) { capture.Reject(); }
        }

        private static Sections Classify(string filename, out bool autosave, out int slot)
        {
            autosave = filename?.StartsWith("autosave_slot_", StringComparison.Ordinal) == true;
            slot = -1;
            if (!autosave && filename?.StartsWith("slot_", StringComparison.Ordinal) != true) return Sections.None;

            int slotStart = autosave ? "autosave_slot_".Length : "slot_".Length;
            int end = slotStart;
            int value = 0;
            while (end < filename.Length && filename[end] >= '0' && filename[end] <= '9')
            {
                int digit = filename[end++] - '0';
                value = value < 0 || value > (int.MaxValue - digit) / 10 ? -1 : value * 10 + digit;
            }
            if (end == slotStart || end == filename.Length || filename[end] != '_') return Sections.None;
            slot = value;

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
