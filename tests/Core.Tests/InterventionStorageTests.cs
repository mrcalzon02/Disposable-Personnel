using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class InterventionStorageTests
{
    private sealed class CountingRandom : Random
    {
        internal int Rolls;
        public override int Next(int maxValue) { Rolls++; return 0; }
    }

    internal static void Run()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dp-intents-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { ReopenAndReconcile(Path.Combine(dir, "operations.db")); }
        finally { Directory.Delete(dir, true); }
    }

    private static void ReopenAndReconcile(string path)
    {
        var key = new DeploymentKey("save-one", "mission");
        var otherSave = new DeploymentKey("save-two", "mission");
        var rule = new SimulationRule(SimulatedAction.Food, true, 10000);
        var enabled = new SimulationSettings(true, 10, new[] { rule });
        var noEvents = new SimulationSettings(true, 10, Array.Empty<SimulationRule>());
        var random = new CountingRandom();
        var offline = InterventionSource.OfflineSimulation;
        var twitch = InterventionSource.Twitch;
        string claim;
        using (var db = new OperationsDatabase(path, "channel", "profile"))
        {
            Check(db.CheckOfflineIntervention(key, 10, enabled, true, true, random, _ => true).Decision ==
                SimulationDecision.Inactive && random.Rolls == 0, "Live integration suppresses simulation.");
            Check(db.CheckOfflineIntervention(key, 10, enabled, false, false, random, _ => true).Decision ==
                SimulationDecision.Unsafe && random.Rolls == 0, "Unsafe boundary consumed the check.");
            Check(db.CheckOfflineIntervention(key, 10, enabled, false, true, random, _ => true).Decision ==
                SimulationDecision.Selected && random.Rolls == 1, "Expected one selected offline action.");
            Check(db.CheckOfflineIntervention(key, 20, noEvents, false, true, random, _ => true).Decision ==
                SimulationDecision.NoEvent, "No-event decision lost.");
            Check(db.CheckOfflineIntervention(key, 30, enabled, false, true, random, _ => false).Decision ==
                SimulationDecision.NotPermitted, "Blocked action was re-rolled.");
            Check(db.ReadInterventions(key, InterventionPhase.Pending, 0, 10).Single().Action == SimulatedAction.Food,
                "Only a permitted selection may queue.");
            Check(db.TryClaimIntervention(key, offline, "offline-check:10", out claim) && claim != null,
                "Pending offline action did not issue a dispatch claim.");
            Check(db.RecordVerifiedReward(key, twitch, "delivery-1", "redemption-1", "reward-A",
                SimulatedAction.Medical, VerifiedRewardStatus.Unfulfilled) == MutationResult.Applied,
                "Verified provider grant was not recorded.");
        }
        using (var db = new OperationsDatabase(path, "channel", "profile"))
        using (var second = new OperationsDatabase(path, "channel", "profile"))
        {
            int rolls = random.Rolls;
            foreach (int turn in new[] { 10, 20, 30 })
            {
                Check(db.CheckOfflineIntervention(key, turn, enabled, false, true, random, _ => true).Decision ==
                    SimulationDecision.AlreadyChecked, "Restart replayed an offline check.");
            }
            Check(random.Rolls == rolls, "A previously checked turn consumed randomness.");
            Check(db.FindIntervention(key, offline, "offline-check:10").Phase == InterventionPhase.Claimed &&
                !db.TryClaimIntervention(key, offline, "offline-check:10", out _),
                "Ambiguous dispatch became eligible after restart.");
            Check(db.ConfirmIntervention(key, offline, "offline-check:10", "foreign-claim", "exec-1") == MutationResult.Conflict &&
                db.ConfirmIntervention(key, offline, "offline-check:10", claim, "exec-1") == MutationResult.Applied &&
                db.ConfirmIntervention(key, offline, "offline-check:10", claim, "exec-1") == MutationResult.Duplicate &&
                db.ConfirmIntervention(key, offline, "offline-check:10", claim, "other-proof") == MutationResult.Conflict,
                "Execution proof did not bind to its original claim.");
            Check(db.RecordVerifiedReward(key, twitch, "delivery-1", "redemption-1", "reward-A",
                SimulatedAction.Medical, VerifiedRewardStatus.Unfulfilled) == MutationResult.Duplicate &&
                db.RecordVerifiedReward(otherSave, twitch, "other-delivery", "redemption-1", "reward-A",
                SimulatedAction.Medical, VerifiedRewardStatus.Unfulfilled) == MutationResult.Conflict &&
                db.RecordVerifiedReward(key, twitch, "delivery-1", "redemption-1", "reward-altered",
                SimulatedAction.Medical, VerifiedRewardStatus.Unfulfilled) == MutationResult.Conflict,
                "A replay changed the bound mission or reward payload.");

            var claims = new[]
            {
                Task.Run(() => db.TryClaimIntervention(key, twitch, "redemption-1", out _)),
                Task.Run(() => second.TryClaimIntervention(key, twitch, "redemption-1", out _))
            };
            Task.WaitAll(claims);
            Check(claims.Count(task => task.Result) == 1, "Concurrent dispatch acquired more than one claim.");
            var reward = db.FindIntervention(key, twitch, "redemption-1");
            Check(db.ConfirmIntervention(key, twitch, "redemption-1", reward.ClaimId, "exec-1") == MutationResult.Conflict,
                "Two interventions shared one execution receipt.");
            Check(db.RecordVerifiedReward(key, twitch, "delivery-2", "redemption-1", "reward-A",
                SimulatedAction.Medical, VerifiedRewardStatus.Fulfilled) == MutationResult.Applied &&
                db.FindIntervention(key, twitch, "redemption-1").Phase == InterventionPhase.Claimed,
                "Provider fulfillment was mistaken for evidence of game execution.");

            db.RecordVerifiedReward(key, twitch, "canceled-first", "redemption-2", "reward-A",
                SimulatedAction.Medical, VerifiedRewardStatus.Canceled);
            db.RecordVerifiedReward(key, twitch, "stale-unfulfilled", "redemption-2", "reward-A",
                SimulatedAction.Medical, VerifiedRewardStatus.Unfulfilled);
            Check(!db.TryClaimIntervention(key, twitch, "redemption-2", out _) &&
                db.FindIntervention(key, twitch, "redemption-2").RewardStatus == VerifiedRewardStatus.Canceled,
                "A late redemption event reopened canceled work.");
            Check(db.CheckOfflineIntervention(otherSave, 10, enabled, false, true, random, _ => true).Decision ==
                SimulationDecision.Selected, "Offline checks crossed save lineages.");

            // A failed checkpoint write must roll back the intent inserted immediately before it.
            using (var raw = new SqliteStore(path))
                raw.Execute("CREATE TRIGGER fail_checkpoint BEFORE INSERT ON simulation_checkpoint " +
                    "WHEN NEW.last_turn=40 BEGIN SELECT RAISE(ABORT,'fixture'); END");
            try
            {
                db.CheckOfflineIntervention(key, 40, enabled, false, true, random, _ => true);
                throw new Exception("Expected a failed checkpoint write.");
            }
            catch (SqliteStoreException) { }
            Check(db.FindIntervention(key, offline, "offline-check:40") == null, "Uncheckpointed intent escaped rollback.");
        }
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
}
