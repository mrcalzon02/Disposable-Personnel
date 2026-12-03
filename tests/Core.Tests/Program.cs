using System;
using System.Collections.Generic;
using System.Linq;
using DisposablePersonnel.Core;

internal static class Program
{
    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new Exception(detail);
    }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static PersonnelEntry Person(string id, bool eligible = true, string alias = null, string channel = "fixture-channel") =>
        new PersonnelEntry(channel, id, alias ?? id, eligible);
    private static RosterSnapshot Roster(int count, int ineligibleEvery = 0) =>
        new RosterSnapshot("fixture-channel", Enumerable.Range(0, count).Select(i =>
            Person("id-" + i, ineligibleEvery == 0 || i % ineligibleEvery != 0, "Crew " + i.ToString("D5"))));

    private static void CrewCapAndEligibility()
    {
        foreach (int n in new[] { 0, 1, 49, 50, 51, 1000, 10000 })
        {
            var roster = Roster(n);
            var visit = CrewVisit.Create(roster, "visit", 50, new Random(7));
            Check(visit.Slots.Count == Math.Min(n, 50), "Population cap at " + n);
            Check(visit.Slots.Select(s => s.Person.ViewerId).Distinct().Count() == visit.Slots.Count, "Duplicate viewer");
            Check(visit.Slots.All(s => s.Slot >= 0 && s.Slot < 50 && s.Person.Eligible), "Invalid slot");
        }
        var filtered = CrewVisit.Create(Roster(100, 2), "filtered", 50, new Random(2));
        Check(filtered.Slots.Count == 50 && filtered.Slots.All(s => s.Person.Eligible), "Eligibility filter");
        Check(CrewVisit.Create(Roster(100), "zero", 0, new Random(1)).Slots.Count == 0, "Zero budget");
        Check(CrewVisit.Create(Roster(100), "low", 12, new Random(1)).Slots.Count == 12, "Reduced budget");
        Throws<ArgumentOutOfRangeException>(() => CrewVisit.Create(Roster(1), "over", 51, new Random(1)));
        Throws<ArgumentException>(() => new RosterSnapshot("fixture-channel", new[] { Person("same"), Person("same") }));
        Throws<ArgumentException>(() => new RosterSnapshot("fixture-channel", new[] { Person("foreign", channel: "foreign") }));
    }

    private static void CrewSamplingAndStableRemoval()
    {
        var roster = Roster(100);
        var a = CrewVisit.Create(roster, "first", 50, new Random(123));
        var b = CrewVisit.Create(roster, "second", 50, new Random(123));
        Check(a.Slots.Select(s => s.Person.ViewerId).SequenceEqual(b.Slots.Select(s => s.Person.ViewerId)), "Seed repeat");
        var removed = a.Without(a.Slots[5].Person.ViewerId);
        Check(removed.Slots.Count == 49 && removed.VisitId == a.VisitId && a.Slots.Count == 50, "Immutable removal");
        foreach (var slot in removed.Slots) Check(a.Slots.Any(old => old.Slot == slot.Slot && old.Person.ViewerId == slot.Person.ViewerId), "Binding shifted");
        var counts = roster.Entries.ToDictionary(p => p.ViewerId, p => 0);
        var random = new Random(314159);
        for (int i = 0; i < 2000; i++)
            foreach (var slot in CrewVisit.Create(roster, "sample", 10, random).Slots) counts[slot.Person.ViewerId]++;
        // Deterministic smoke check against systematic exclusion; not a proof of randomness.
        Check(counts.Values.All(v => v >= 100 && v <= 300), "Strong sampling bias");
    }

    private static void HrPaging()
    {
        var roster = Roster(10000);
        var visit = CrewVisit.Create(roster, "visit", 50, new Random(17));
        var present = roster.Query("", RosterFilter.Aboard, 0, 50, visit);
        var elsewhere = roster.Query("", RosterFilter.Elsewhere, 0, 50, visit);
        Check(present.TotalMatches == 50 && elsewhere.TotalMatches == 9950, "Presence counts");
        var missing = elsewhere.Rows[0];
        Check(roster.Query(missing.Alias.ToLowerInvariant(), RosterFilter.All, 0, 10).Rows.Single().ViewerId == missing.ViewerId, "Find nonspawned person");
        var all = new HashSet<string>();
        int? offset = 0;
        while (offset.HasValue)
        {
            var page = roster.Query("", RosterFilter.All, offset.Value, 100);
            Check(page.Rows.Count <= 100 && page.TotalMatches == 10000, "Page bound");
            foreach (var row in page.Rows) Check(all.Add(row.ViewerId), "Duplicate page row");
            offset = page.NextOffset;
        }
        Check(all.Count == 10000, "Full roster reachable");
        Check(roster.Query("", RosterFilter.All, int.MaxValue, 100).Rows.Count == 0, "Out of range offset");
        Throws<ArgumentOutOfRangeException>(() => roster.Query("", RosterFilter.All, 0, 101));
        var other = CrewVisit.Create(new RosterSnapshot("foreign", new[] { Person("id", channel: "foreign") }), "foreign", 1, new Random(1));
        Throws<ArgumentException>(() => roster.Query("", RosterFilter.Aboard, 0, 50, other));
    }

    private static void MissionReceipts()
    {
        var ledger = new DeploymentLedger("fixture-channel");
        var first = new DeploymentKey("save-A", "mission-4");
        var second = new DeploymentKey("save-B", "mission-4");
        var third = new DeploymentKey("save-A", "mission-5");
        var a = Person("alden");
        Check(ledger.RecordAssignment(first, a) == MutationResult.Applied, "New assignment");
        Check(ledger.RecordAssignment(new DeploymentKey("save-A", "mission-4"), Person("alden", alias: "Renamed")) == MutationResult.Duplicate, "Resume or rename");
        Check(ledger.RecordAssignment(first, Person("different")) == MutationResult.Conflict, "Name reroll");
        Check(ledger.RecordAssignment(second, Person("alden", channel: "foreign")) == MutationResult.Rejected, "Wrong channel");
        Check(ledger.RecordAssignment(second, a) == MutationResult.Applied, "Separate save");
        Check(ledger.RecordAssignment(third, Person("retired", false)) == MutationResult.Rejected, "Ineligible");
        Check(ledger.RecordAssignment(third, a) == MutationResult.Applied, "New mission");
        var extraction = new MissionResult(MissionOutcome.Extracted, 27, 100);
        Check(ledger.RecordResult(first, extraction) == MutationResult.Applied, "Finish");
        Check(ledger.RecordResult(first, new MissionResult(MissionOutcome.Extracted, 27, 100)) == MutationResult.Duplicate, "Duplicate finish");
        Check(ledger.RecordResult(first, new MissionResult(MissionOutcome.Died, 27, 100)) == MutationResult.Conflict, "Conflicting outcome");
        Check(ledger.RecordResult(second, new MissionResult(MissionOutcome.Died, null, 20)) == MutationResult.Applied, "Death and unknown stats");
        Check(ledger.RecordResult(new DeploymentKey("unknown", "unknown"), extraction) == MutationResult.Rejected, "Unassigned result");
        var stats = ledger.GetCareer("alden");
        Check(stats.Assigned == 3 && stats.Finalized == 2 && stats.Extracted == 1 && stats.Casualties == 1, "Outcome totals");
        Check(stats.KnownKills == 27 && stats.DeploymentsWithKnownKills == 1 && stats.LongestKnownTurns == 100, "Known vs unknown metrics");
    }

    private static MutationResult Move(SupplyLot lot, string id, SupplyBucket from, SupplyBucket to, int count) =>
        lot.RecordVerifiedMove("save-A", "mission-4", id, from, to, count);

    private static void QuantumRecovery()
    {
        var lot = new SupplyLot("save-A", "mission-4", "lot", "native-provenance", 100);
        Check(Move(lot, "inspect", SupplyBucket.QuantumLinked, SupplyBucket.ExaminedUnused, 60) == MutationResult.Applied, "Inspect partial");
        Check(Move(lot, "use", SupplyBucket.ExaminedUnused, SupplyBucket.ExpendedOrLost, 30) == MutationResult.Applied, "Use 30");
        Check(Move(lot, "recall-linked", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 40) == MutationResult.Applied, "Recall untouched");
        Check(Move(lot, "recover-used-container", SupplyBucket.ExaminedUnused, SupplyBucket.Reclaimed, 30) == MutationResult.Applied, "Recover unused");
        Check(lot.Quantity(SupplyBucket.Reclaimed) == 70 && lot.Quantity(SupplyBucket.ExpendedOrLost) == 30 && lot.Conserved, "100=70+30");
        Check(Move(lot, "recall-linked", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 40) == MutationResult.Duplicate, "Duplicate recall");
        Check(Move(lot, "recall-linked", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 41) == MutationResult.Conflict, "Operation conflict");
        Check(Move(lot, "resurrect", SupplyBucket.ExpendedOrLost, SupplyBucket.Reclaimed, 1) == MutationResult.Rejected, "No resurrection");
        var untouched = new SupplyLot("save-A", "mission-4", "untouched", "native-untouched", 100);
        Check(Move(untouched, "all", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 100) == MutationResult.Applied &&
            untouched.Quantity(SupplyBucket.Reclaimed) == 100 && untouched.Conserved, "Unreached container");
    }

    private static void SupplyScopeAndUncertainty()
    {
        var lot = new SupplyLot("save-A", "mission-4", "lot", "provenance", 10);
        Check(lot.RecordVerifiedMove("save-B", "mission-4", "foreign", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 1) == MutationResult.Rejected, "Wrong save");
        Check(Move(lot, "too-many", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 11) == MutationResult.Rejected, "Cannot over-credit");
        Check(Move(lot, "zero", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 0) == MutationResult.Rejected, "Zero move");
        Check(Move(lot, "extract", SupplyBucket.QuantumLinked, SupplyBucket.NormallyExtracted, 3) == MutationResult.Applied, "Normal extraction");
        Check(Move(lot, "double-credit", SupplyBucket.NormallyExtracted, SupplyBucket.Reclaimed, 3) == MutationResult.Rejected, "No double extraction credit");
        Check(Move(lot, "uncertain", SupplyBucket.QuantumLinked, SupplyBucket.Unresolved, 2) == MutationResult.Applied, "Quarantine");
        Check(Move(lot, "verified-recovery", SupplyBucket.Unresolved, SupplyBucket.Reclaimed, 2) == MutationResult.Applied, "Verified reconciliation");
        Check(Move(lot, "remaining", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 5) == MutationResult.Applied, "Remaining issued stock");
        Check(lot.Quantity(SupplyBucket.Reclaimed) == 7 && lot.Quantity(SupplyBucket.NormallyExtracted) == 3 && lot.Conserved, "Lot conserved");
        Throws<ArgumentOutOfRangeException>(() => new SupplyLot("save-A", "mission-4", "bad", "bad", 0));
    }

    private sealed class FixedRoll : Random
    {
        private readonly int value;
        public FixedRoll(int value) { this.value = value; }
        public override int Next(int maxValue)
        {
            if (value < 0 || value >= maxValue) throw new Exception("Unexpected random range");
            return value;
        }
    }

    private static void OfflineSimulationChecks()
    {
        var defaults = SimulationSettings.Default();
        Check(!defaults.Enabled && defaults.TurnInterval == 10 && defaults.NoEventBasisPoints == 7400, "Opt-in defaults");
        var settings = new SimulationSettings(true, 10, new[] {
            new SimulationRule(SimulatedAction.Medical, true, 500),
            new SimulationRule(SimulatedAction.Ammunition, false, 10000),
            new SimulationRule(SimulatedAction.Food, true, 300)
        });
        Check(settings.NoEventBasisPoints == 9200, "Disabled rule has no weight");
        Throws<ArgumentException>(() => new SimulationSettings(true, 10, new[] {
            new SimulationRule(SimulatedAction.Medical, true, 6000),
            new SimulationRule(SimulatedAction.Food, true, 5000)
        }));
        Throws<ArgumentException>(() => new SimulationSettings(true, 10, new[] {
            new SimulationRule(SimulatedAction.Medical, false, 1),
            new SimulationRule(SimulatedAction.Medical, true, 1)
        }));
        var scheduler = new OfflineSimulation("save-A", "mission-4", settings);
        Check(scheduler.Evaluate(10, true, true, null, null).Decision == SimulationDecision.Inactive, "Twitch enabled, even disconnected");
        Check(scheduler.Evaluate(10, false, false, null, null).Decision == SimulationDecision.Unsafe, "Unsafe boundary");
        Check(scheduler.Evaluate(9, false, true, null, null).Decision == SimulationDecision.NotDue, "Not due");
        var first = scheduler.Evaluate(10, false, true, new FixedRoll(499), _ => true);
        Check(first.Decision == SimulationDecision.Selected && first.Intent.Action == SimulatedAction.Medical &&
            first.Intent.SaveLineageId == "save-A" && first.Intent.MissionId == "mission-4" &&
            first.Intent.ReceiptId == "offline-check:10", "First categorical range");
        Check(scheduler.Evaluate(10, false, true, null, null).Decision == SimulationDecision.AlreadyChecked, "Duplicate turn");
        Check(scheduler.Evaluate(20, false, true, new FixedRoll(500), _ => false).Decision == SimulationDecision.NotPermitted, "No reroll on unavailable action");
        Check(scheduler.Evaluate(30, false, true, new FixedRoll(799), _ => true).Intent.Action == SimulatedAction.Food, "Second range");
        Check(scheduler.Evaluate(40, false, true, new FixedRoll(800), _ => true).Decision == SimulationDecision.NoEvent, "No-event range");
        Check(scheduler.Evaluate(100, false, true, new FixedRoll(0), _ => true).Intent.Turn == 100, "No catch-up");
        var resumed = new OfflineSimulation("save-A", "mission-4", settings, scheduler.LastCheckedTurn);
        Check(resumed.Evaluate(90, false, true, null, null).Decision == SimulationDecision.AlreadyChecked &&
            resumed.Evaluate(100, false, true, null, null).Decision == SimulationDecision.AlreadyChecked, "Restored checkpoint");
        Check(new OfflineSimulation("save-A", "mission-4", defaults).Evaluate(10, false, true, null, null).Decision == SimulationDecision.Inactive, "Default disabled");
    }

    private static int Main()
    {
        var cases = new Action[] { CrewCapAndEligibility, CrewSamplingAndStableRemoval, HrPaging, MissionReceipts, QuantumRecovery, SupplyScopeAndUncertainty, OfflineSimulationChecks };
        int failed = 0;
        foreach (var test in cases)
        {
            try { test(); Console.WriteLine("PASS " + test.Method.Name); }
            catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL " + test.Method.Name + ": " + ex.Message); }
        }
        Console.WriteLine((cases.Length - failed) + "/" + cases.Length + " portable fixture groups passed.");
        return failed == 0 ? 0 : 1;
    }
}
