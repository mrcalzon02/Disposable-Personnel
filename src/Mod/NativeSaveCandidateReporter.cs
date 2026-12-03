using System;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Persistence;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    // One reservation covers native capture and the worker. A save attempt
    // that arrives while busy still invalidates the previous comparison.
    internal sealed class NativeSaveCandidateReporter
    {
        private static int inFlight;
        private static long saveSequence;
        private static SaveMatch lastSave;

        private sealed class SaveMatch
        {
            internal readonly long Sequence;
            internal readonly int Slot;
            internal readonly bool Autosave;
            internal readonly string Fingerprint;

            internal SaveMatch(long sequence, int slot, bool autosave, string fingerprint)
            {
                Sequence = sequence;
                Slot = slot;
                Autosave = autosave;
                Fingerprint = fingerprint;
            }
        }

        private readonly bool isSave;
        private readonly long sequence;
        private readonly int? requestedSlot;
        private readonly bool requestedAutosave;
        private readonly SaveRevisionCapture capture;
        private int slot = -1;
        private bool autosave;
        private bool completed;

        private NativeSaveCandidateReporter(bool isSave, long sequence, int? requestedSlot, bool requestedAutosave)
        {
            this.isSave = isSave;
            this.sequence = sequence;
            this.requestedSlot = requestedSlot;
            this.requestedAutosave = requestedAutosave;
            capture = new SaveRevisionCapture(isSave ? SaveCaptureMode.Save : SaveCaptureMode.Load);
        }

        internal static void InvalidateSaveComparison() => Interlocked.Increment(ref saveSequence);

        internal static NativeSaveCandidateReporter Begin(bool isSave, int? requestedSlot, bool requestedAutosave)
        {
            long sequence = isSave ? Interlocked.Increment(ref saveSequence) : Volatile.Read(ref saveSequence);
            if (Interlocked.CompareExchange(ref inFlight, 1, 0) != 0) return null;
            try { return new NativeSaveCandidateReporter(isSave, sequence, requestedSlot, requestedAutosave); }
            catch (Exception)
            {
                Interlocked.Exchange(ref inFlight, 0);
                return null;
            }
        }

        internal void Reject() => capture.Reject();

        internal void AddBinary(CapturedSaveSection section, int slot, bool autosave, byte[] content)
        {
            if (ObserveGroup(slot, autosave)) capture.AddBinary(section, slot, autosave, content);
        }

        internal void AddText(CapturedSaveSection section, int slot, bool autosave, string content)
        {
            if (ObserveGroup(slot, autosave)) capture.AddText(section, slot, autosave, content);
        }

        private bool ObserveGroup(int slot, bool autosave)
        {
            if (autosave != requestedAutosave || (requestedSlot.HasValue && slot != requestedSlot.Value))
            {
                capture.Reject();
                return false;
            }
            // The capture also checks that every observed section uses the same slot.
            if (this.slot == -1)
            {
                this.slot = slot;
                this.autosave = autosave;
            }
            return true;
        }

        internal void Complete(bool nativeCallSucceeded)
        {
            if (completed) return;
            completed = true;
            bool queued = false;
            try
            {
                var candidate = capture.Seal(nativeCallSucceeded);
                if (candidate == null)
                {
                    Log(isSave ? "Save attempt yielded no coherent candidate." : "Load attempt yielded no coherent candidate.");
                    return;
                }

                // The worker retains only the immutable candidate and the
                // routing fields. No mutable native objects or paths escape.
                bool observedSave = isSave, observedAutosave = autosave;
                long observedSequence = sequence;
                int observedSlot = slot;
                _ = Task.Run(() => Report(candidate, observedSave, observedSequence, observedSlot, observedAutosave));
                queued = true;
            }
            catch (Exception) { Log("Save revision capture unavailable."); }
            finally
            {
                if (!queued) Interlocked.Exchange(ref inFlight, 0);
            }
        }

        private static void Report(SaveRevisionCandidate candidate, bool isSave, long sequence, int slot, bool autosave)
        {
            try
            {
                string fingerprint = candidate.ComputeFingerprint();
                long latest = Volatile.Read(ref saveSequence);
                if (isSave)
                {
                    if (latest == sequence) lastSave = new SaveMatch(sequence, slot, autosave, fingerprint);
                    Log("Coherent save candidate observed.");
                }
                else if (lastSave == null || latest != sequence || lastSave.Sequence != sequence ||
                    lastSave.Slot != slot || lastSave.Autosave != autosave)
                    Log("Coherent load candidate observed. No comparable save candidate.");
                else if (string.Equals(fingerprint, lastSave.Fingerprint, StringComparison.Ordinal))
                    Log("Coherent load candidate observed. Observed save candidate matches.");
                else
                    Log("Coherent load candidate observed. Observed save candidate differs.");
            }
            catch (Exception) { Log("Save revision candidate hashing unavailable."); }
            finally { Interlocked.Exchange(ref inFlight, 0); }
        }

        private static void Log(string message)
        {
            try { Debug.Log("[Disposable Personnel] " + message); }
            catch (Exception) { }
        }
    }
}
