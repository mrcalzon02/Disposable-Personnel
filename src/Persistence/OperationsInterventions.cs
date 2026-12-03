using System;
using System.Collections.Generic;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum InterventionSource { OfflineSimulation, Twitch, Streamlabs }
    public enum InterventionPhase { Pending, Claimed, Verified, Closed }
    public enum VerifiedRewardStatus { Unfulfilled, Fulfilled, Canceled }

    public sealed class InterventionRecord
    {
        public long Sequence { get; }
        public DeploymentKey Key { get; }
        public InterventionSource Source { get; }
        public string ReceiptId { get; }
        public SimulatedAction Action { get; }
        public InterventionPhase Phase { get; }
        public string ClaimId { get; }
        public string ExecutionReceiptId { get; }
        public string RewardId { get; }
        public VerifiedRewardStatus? RewardStatus { get; }

        internal InterventionRecord(SqliteRow row)
        {
            Sequence = row.GetInt64(0);
            Key = new DeploymentKey(row.GetString(1), row.GetString(2));
            Source = (InterventionSource)row.GetInt64(3);
            ReceiptId = row.GetString(4);
            Action = (SimulatedAction)row.GetInt64(5);
            Phase = (InterventionPhase)row.GetInt64(6);
            ClaimId = row.GetString(7);
            ExecutionReceiptId = row.GetString(8);
            RewardId = row.GetString(9);
            RewardStatus = row.IsNull(10) ? (VerifiedRewardStatus?)null : (VerifiedRewardStatus)row.GetInt64(10);
        }
    }

    public sealed partial class OperationsDatabase
    {
        private const string InterventionFields =
            "sequence,lineage,mission,source,receipt,action,phase,claim,execution,reward,provider_status";

        private void InitializeInterventions()
        {
            store.Transaction(() =>
            {
                store.Execute(@"CREATE TABLE IF NOT EXISTS simulation_checkpoint(
                    lineage TEXT NOT NULL, mission TEXT NOT NULL, last_turn INTEGER NOT NULL CHECK(last_turn>0),
                    decision INTEGER NOT NULL, PRIMARY KEY(lineage,mission))");
                store.Execute(@"CREATE TABLE IF NOT EXISTS intervention(
                    sequence INTEGER PRIMARY KEY, lineage TEXT NOT NULL, mission TEXT NOT NULL,
                    source INTEGER NOT NULL CHECK(source BETWEEN 0 AND 2), receipt TEXT NOT NULL, action INTEGER NOT NULL,
                    phase INTEGER NOT NULL CHECK(phase BETWEEN 0 AND 3), claim TEXT, execution TEXT, reward TEXT,
                    provider_status INTEGER CHECK(provider_status BETWEEN 0 AND 2),
                    UNIQUE(lineage,mission,source,receipt), UNIQUE(lineage,mission,execution),
                    CHECK((source=0 AND reward IS NULL AND provider_status IS NULL) OR
                          (source<>0 AND reward IS NOT NULL AND provider_status IS NOT NULL)),
                    CHECK((phase IN (0,3) AND claim IS NULL AND execution IS NULL) OR
                          (phase=1 AND claim IS NOT NULL AND execution IS NULL) OR
                          (phase=2 AND claim IS NOT NULL AND execution IS NOT NULL)))");
                store.Execute(@"CREATE INDEX IF NOT EXISTS intervention_queue
                    ON intervention(lineage,mission,phase,sequence)");
                store.Execute(@"CREATE UNIQUE INDEX IF NOT EXISTS intervention_provider_receipt
                    ON intervention(source,receipt) WHERE source<>0");
                store.Execute(@"CREATE TABLE IF NOT EXISTS reward_event(
                    source INTEGER NOT NULL, event TEXT NOT NULL, intent INTEGER NOT NULL,
                    status INTEGER NOT NULL CHECK(status BETWEEN 0 AND 2), PRIMARY KEY(source,event),
                    FOREIGN KEY(intent) REFERENCES intervention(sequence))");
            });
        }

        // The caller supplies a local policy snapshot. The random roll and
        // permission check run only for a due, unconsumed mission turn.
        public SimulationCheck CheckOfflineIntervention(DeploymentKey key, int turn, SimulationSettings settings,
            bool twitchEnabled, bool safeBoundary, Random random, Func<SimulatedAction, bool> permitted)
        {
            if (!ValidKey(key)) throw new ArgumentException("Valid save and mission required.", nameof(key));
            return store.Transaction(() =>
            {
                int last = Convert.ToInt32(store.Scalar("SELECT last_turn FROM simulation_checkpoint WHERE lineage=? AND mission=?",
                    key.SaveLineageId, key.NativeMissionId));
                var simulation = new OfflineSimulation(key.SaveLineageId, key.NativeMissionId, settings, last);
                var check = simulation.Evaluate(turn, twitchEnabled, safeBoundary, random, permitted);
                if (last == simulation.LastCheckedTurn) return check;

                var intent = check.Intent;
                if (intent != null)
                    store.Execute("INSERT INTO intervention(lineage,mission,source,receipt,action,phase) VALUES(?,?,0,?,?,0)",
                        key.SaveLineageId, key.NativeMissionId, intent.ReceiptId, (int)intent.Action);
                store.Execute("INSERT OR REPLACE INTO simulation_checkpoint(lineage,mission,last_turn,decision) VALUES(?,?,?,?)",
                    key.SaveLineageId, key.NativeMissionId, turn, (int)check.Decision);
                return check;
            });
        }

        // The authenticated adapter has already checked ownership, reward mapping,
        // channel, and status. Persist only stable identifiers and the mapped action.
        public MutationResult RecordVerifiedReward(DeploymentKey key, InterventionSource source, string eventId,
            string redemptionId, string rewardId, SimulatedAction action, VerifiedRewardStatus status)
        {
            if (!ValidKey(key) || (source != InterventionSource.Twitch && source != InterventionSource.Streamlabs) ||
                !ValidId(eventId) || !ValidId(redemptionId) || !ValidId(rewardId) ||
                !Enum.IsDefined(typeof(SimulatedAction), action) || !Enum.IsDefined(typeof(VerifiedRewardStatus), status))
                return MutationResult.Rejected;
            return store.Transaction(() =>
            {
                var events = store.Query(@"SELECT i.lineage,i.mission,i.receipt,i.reward,i.action,e.status
                    FROM reward_event e JOIN intervention i ON i.sequence=e.intent
                    WHERE e.source=? AND e.event=?", row => row.GetString(0) == key.SaveLineageId &&
                    row.GetString(1) == key.NativeMissionId && row.GetString(2) == redemptionId &&
                    row.GetString(3) == rewardId && row.GetInt64(4) == (int)action && row.GetInt64(5) == (int)status,
                    (int)source, eventId);
                if (events.Count != 0) return events[0] ? MutationResult.Duplicate : MutationResult.Conflict;

                var existing = store.Query("SELECT " + InterventionFields + " FROM intervention WHERE source=? AND receipt=?",
                    row => new InterventionRecord(row), (int)source, redemptionId);
                long sequence;
                if (existing.Count == 0)
                {
                    var phase = status == VerifiedRewardStatus.Unfulfilled ? InterventionPhase.Pending : InterventionPhase.Closed;
                    store.Execute(@"INSERT INTO intervention(lineage,mission,source,receipt,action,phase,reward,provider_status)
                        VALUES(?,?,?,?,?,?,?,?)", key.SaveLineageId, key.NativeMissionId, (int)source, redemptionId,
                        (int)action, (int)phase, rewardId, (int)status);
                    sequence = (long)store.Scalar("SELECT last_insert_rowid()");
                }
                else
                {
                    var prior = existing[0];
                    if (!prior.Key.Equals(key) || prior.RewardId != rewardId || prior.Action != action)
                        return MutationResult.Conflict;
                    sequence = prior.Sequence;
                    if (status != VerifiedRewardStatus.Unfulfilled && status != prior.RewardStatus)
                    {
                        if (prior.RewardStatus != VerifiedRewardStatus.Unfulfilled) return MutationResult.Conflict;
                        // Provider fulfillment/cancellation closes only unclaimed work.
                        // A prior local claim still needs independent execution evidence.
                        store.Execute(@"UPDATE intervention SET provider_status=?,
                            phase=CASE WHEN phase=0 THEN 3 ELSE phase END WHERE sequence=?", (int)status, sequence);
                    }
                }
                store.Execute("INSERT INTO reward_event(source,event,intent,status) VALUES(?,?,?,?)",
                    (int)source, eventId, sequence, (int)status);
                return MutationResult.Applied;
            });
        }

        public InterventionRecord FindIntervention(DeploymentKey key, InterventionSource source, string receiptId)
        {
            if (!ValidKey(key) || !ValidId(receiptId) || !Enum.IsDefined(typeof(InterventionSource), source))
                throw new ArgumentException("Valid scoped intervention required.");
            var rows = store.Query("SELECT " + InterventionFields +
                " FROM intervention WHERE lineage=? AND mission=? AND source=? AND receipt=?",
                row => new InterventionRecord(row), key.SaveLineageId, key.NativeMissionId, (int)source, receiptId);
            return rows.Count == 0 ? null : rows[0];
        }

        public List<InterventionRecord> ReadInterventions(DeploymentKey key, InterventionPhase phase,
            long afterSequence, int limit)
        {
            if (!ValidKey(key) || !Enum.IsDefined(typeof(InterventionPhase), phase))
                throw new ArgumentException("Valid mission and intervention phase required.");
            if (afterSequence < 0) throw new ArgumentOutOfRangeException(nameof(afterSequence));
            if (limit < 1 || limit > MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(limit));
            return store.Query("SELECT " + InterventionFields +
                " FROM intervention WHERE lineage=? AND mission=? AND phase=? AND sequence>? ORDER BY sequence LIMIT ?",
                row => new InterventionRecord(row), key.SaveLineageId, key.NativeMissionId, (int)phase, afterSequence, limit);
        }

        // Only true authorizes the caller to dispatch. A crash after this point
        // leaves a claim for explicit reconciliation. No timeout requeues it.
        public bool TryClaimIntervention(DeploymentKey key, InterventionSource source, string receiptId, out string claimId)
        {
            claimId = null;
            if (!ValidKey(key) || !ValidId(receiptId) || !Enum.IsDefined(typeof(InterventionSource), source)) return false;
            string id = Guid.NewGuid().ToString("N");
            int affected = store.Execute(@"UPDATE intervention SET phase=1,claim=?
                WHERE lineage=? AND mission=? AND source=? AND receipt=? AND phase=0",
                id, key.SaveLineageId, key.NativeMissionId, (int)source, receiptId);
            if (affected == 0) return false;
            claimId = id;
            return true;
        }

        public MutationResult ConfirmIntervention(DeploymentKey key, InterventionSource source,
            string receiptId, string claimId, string executionReceiptId)
        {
            if (!ValidKey(key) || !Enum.IsDefined(typeof(InterventionSource), source) || !ValidId(receiptId) ||
                !ValidId(claimId) || !ValidId(executionReceiptId)) return MutationResult.Rejected;
            return store.Transaction(() =>
            {
                var intent = FindIntervention(key, source, receiptId);
                if (intent == null || intent.ClaimId == null) return MutationResult.Rejected;
                if (intent.ClaimId != claimId) return MutationResult.Conflict;
                if (intent.Phase == InterventionPhase.Verified)
                    return intent.ExecutionReceiptId == executionReceiptId ? MutationResult.Duplicate : MutationResult.Conflict;
                if (intent.Phase != InterventionPhase.Claimed) return MutationResult.Rejected;
                if (store.Scalar("SELECT 1 FROM intervention WHERE lineage=? AND mission=? AND execution=?",
                    key.SaveLineageId, key.NativeMissionId, executionReceiptId) != null) return MutationResult.Conflict;
                store.Execute("UPDATE intervention SET phase=2,execution=? WHERE sequence=?", executionReceiptId, intent.Sequence);
                return MutationResult.Applied;
            });
        }
    }
}
