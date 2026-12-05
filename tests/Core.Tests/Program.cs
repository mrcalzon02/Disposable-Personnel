using System;
using System.Collections.Generic;
using System.Linq;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Providers;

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
        new PersonnelEntry(channel, id, alias ?? id, eligible, tacticalAllowed: true);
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
        Check(Assign(ledger, first, a) == MutationResult.Applied, "New assignment");
        Check(Assign(ledger, new DeploymentKey("save-A", "mission-4"), Person("alden", alias: "Renamed")) == MutationResult.Duplicate, "Resume or rename");
        Check(Assign(ledger, first, Person("different")) == MutationResult.Conflict, "Name reroll");
        Check(Assign(ledger, second, Person("alden", channel: "foreign")) == MutationResult.Rejected, "Wrong channel");
        Check(Assign(ledger, second, a) == MutationResult.Applied, "Separate save");
        Check(Assign(ledger, third, Person("retired", false)) == MutationResult.Rejected, "Ineligible");
        Check(Assign(ledger, third, a) == MutationResult.Applied, "New mission");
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

    private static ServiceRoleCatalog Catalog() => new ServiceRoleCatalog(new[]
    {
        new ServiceRole("crew", "Crewman", ServiceBranch.Crew, true, true, false),
        new ServiceRole("clone.fixture", "Synthetic clone A", ServiceBranch.Clone, true, true, true),
        new ServiceRole("clone.other", "Synthetic clone B", ServiceBranch.Clone, true, false, true),
        new ServiceRole("bot.fixture", "Synthetic bot", ServiceBranch.Bot, true, true, true),
        new ServiceRole("bot.missing", "Unavailable bot", ServiceBranch.Bot, false, false, false)
    });

    private static MutationResult Assign(DeploymentLedger ledger, DeploymentKey key, PersonnelEntry person) =>
        ledger.RecordAssignment(key, person.WithServiceRole("clone.fixture"), Catalog(), "clone.fixture");

    private static void ServiceRolePreferences()
    {
        var catalog = Catalog();
        var prefs = new ServicePreferences("fixture-channel");
        var person = Person("alden");
        var first = prefs.Enlist(person,catalog,new Random(4));
        Check(catalog.Find(first.ServiceRoleId).Available, "Initial role");
        Check(prefs.Enlist(Person("alden",alias:"Renamed"),catalog,new Random(9)).ServiceRoleId == first.ServiceRoleId, "No reroll");
        var noncombat = new PersonnelEntry("fixture-channel","noncombat","Noncombat",true);
        Check(prefs.Enlist(noncombat,catalog,new Random(2)).ServiceRoleId == "crew", "Consent");
        prefs.ChooseCrew(person);
        long quote = prefs.Find("alden").Revision;
        Check(!prefs.CanRequestTransfer(person,catalog,quote,"bot.missing"), "Unavailable role");
        Check(!prefs.CanRequestTransfer(person,catalog,quote,"crew"), "No paid no-op");
        Check(prefs.CanRequestTransfer(person,catalog,quote,"bot.fixture"), "Specific swap");
        Check(prefs.RecordVerifiedTransfer(person,catalog,"loyalty","r1",quote,"bot.fixture",0) == MutationResult.Rejected, "Invalid credits");
        Check(prefs.RecordVerifiedTransfer(person,catalog,"loyalty","r1",quote,"bot.fixture",100) == MutationResult.Applied, "Verified swap");
        Check(prefs.RecordVerifiedTransfer(person,catalog,"loyalty","r1",quote,"bot.fixture",100) == MutationResult.Duplicate, "Repeat receipt");
        Check(prefs.RecordVerifiedTransfer(person,catalog,"loyalty","r1",quote,"clone.fixture",100) == MutationResult.Conflict, "Receipt conflict");
        var bot = prefs.Enlist(person,catalog,new Random(1));
        Check(catalog.CanBindTactical(bot,"bot.fixture",ServiceBranch.Bot), "Matching bot");
        Check(!catalog.CanBindTactical(bot,"clone.fixture",ServiceBranch.Clone), "No bot as clone");
        var ledger = new DeploymentLedger("fixture-channel");
        Check(ledger.RecordAssignment(new DeploymentKey("save","mission"),bot,catalog,"clone.fixture") == MutationResult.Rejected, "Exact clone only");
        Check(ledger.RecordAssignment(new DeploymentKey("save","other"),noncombat.WithServiceRole("clone.fixture"),catalog,"clone.fixture") == MutationResult.Rejected, "No consent bypass");
        Check(catalog.DeckRepresentation(person.WithServiceRole("clone.other")).Id == "crew", "Visual fallback");
        Check(prefs.ChooseCrew(person) == MutationResult.Applied, "Free crew exit");
        Check(prefs.RecordVerifiedTransfer(person,catalog,"loyalty","r2",quote,"clone.fixture",100) == MutationResult.Rejected, "Stale quote despite same role");
        Check(prefs.RecordVerifiedTransfer(person,catalog,"loyalty","r1",quote,"bot.fixture",100) == MutationResult.Duplicate && prefs.Find("alden").RoleId == "crew", "Old receipt cannot undo exit");
        var branches = new HashSet<ServiceBranch>();
        var random = new Random(87);
        for (int i=0;i<200;i++) branches.Add(catalog.DrawInitial(random,true).Branch);
        Check(branches.Count == 3, "All available branches");
    }

    private static void OfflineNameSources()
    {
        var parsed = OfflineNames.Parse("fixture-channel","\uFEFF# roster\r\nAlden\n  alden  \nRustbucket\n<bad>\n\nCaf\u00e9\nCafe\u0301\nname\u202e",true);
        Check(parsed.Entries.Count == 3 && parsed.DuplicateCount == 2 && parsed.InvalidLines.SequenceEqual(new[] {5,9}), "Parse and reject markup/bidi");
        var again = OfflineNames.Parse("fixture-channel","ALDEN\nRustbucket\nCaf\u00e9",true);
        Check(parsed.Entries.Select(p=>p.ViewerId).SequenceEqual(again.Entries.Select(p=>p.ViewerId)), "Stable normalized IDs");
        Check(parsed.Entries.All(p=>p.Source == PersonnelSource.Offline && p.TacticalAllowed), "Offline source");
        Throws<ArgumentException>(()=>new PersonnelEntry("fixture-channel",parsed.Entries[0].ViewerId,"Fake",true));
        Throws<ArgumentException>(()=>OfflineNames.Parse("fixture-channel",new string('x',OfflineNames.MaximumCharacters+1),true));
        Check(OfflineNames.Parse("fixture-channel","# empty\n\n",true).Entries.Count==0, "Empty list");
        var large = OfflineNames.Parse("fixture-channel",string.Join("\n",Enumerable.Range(0,10000).Select(i=>"Name "+i)),true);
        Check(large.Entries.Count == 10000, "Large local roster");
        Check(CrewVisit.Create(new RosterSnapshot("fixture-channel",large.Entries),"offline-visit",50,new Random(5)).Slots.Count==50, "Offline cap");
        var catalog = Catalog();
        var prefs = new ServicePreferences("fixture-channel");
        var local = parsed.Entries[0];
        Check(prefs.SetOfflineRole(local,catalog,"clone.fixture")==MutationResult.Applied,"Local free role");
        local = prefs.Enlist(local,catalog,new Random(2));
        long revision = prefs.Find(local.ViewerId).Revision;
        Check(!prefs.CanRequestTransfer(local,catalog,revision,"bot.fixture"), "Offline no loyalty");
        Check(prefs.RecordVerifiedTransfer(local,catalog,"loyalty","local",revision,"bot.fixture",100)==MutationResult.Rejected,"Offline receipt rejected");
        var live = Person("live",alias:local.Alias).WithServiceRole("bot.fixture");
        var combined = new RosterSnapshot("fixture-channel",new[]{live,local});
        Check(combined.Entries.Count==2,"Same alias different identities");
        Check(RecruitmentPool.Select(combined,RecruitmentSourceMode.AutomaticFallback,true).Entries.Single().Source==PersonnelSource.Twitch,"Live priority");
        Check(RecruitmentPool.Select(combined,RecruitmentSourceMode.AutomaticFallback,false).Entries.Single().Source==PersonnelSource.Offline,"Disconnected fallback");
        Check(RecruitmentPool.Select(combined,RecruitmentSourceMode.LiveOnly,false).Entries.Count==0,"Live only");
        Check(RecruitmentPool.Select(combined,RecruitmentSourceMode.OfflineOnly,true).Entries.Single().Source==PersonnelSource.Offline,"Offline only");
        Check(RecruitmentPool.Select(combined,RecruitmentSourceMode.AutomaticFallback,true,catalog,"clone.fixture",ServiceBranch.Clone).Entries.Single().Source==PersonnelSource.Offline,"Fallback after exact role filter");
        Check(combined.Query("",RosterFilter.All,0,100,serviceRoleId:"clone.fixture",source:PersonnelSource.Offline).Rows.Single().ViewerId==local.ViewerId,"HR role and source");
    }

    private static void AmbienceCatalogFixtures()
    {
        var parsed = AmbienceCatalog.Parse("\uFEFF# comments\n deck | crew | Coffee is low. \nDECK|CREW|Coffee is low.\nmission|clone|Check equipment.\nany|bot|Systems nominal.\nmission|crew|No tactical crew.\nany|any|Stand by.\ninvalid|crew|Wrong.\ndeck|alien|Wrong.\ndeck|crew|!enlist\ndeck|crew|<b>bad</b>\ndeck|crew|https://example.invalid\ndeck|crew|bad\u202e");
        Check(parsed.Lines.Count == 5 && parsed.InvalidLines.SequenceEqual(new[]{8,9,10,11,12,13}),"Dialogue parsing, dedup, malformed lines");
        Check(parsed.Matching(AmbienceContext.Deck,ServiceBranch.Crew).Count == 2,"Crew lines and wildcard");
        Check(parsed.Matching(AmbienceContext.Mission,ServiceBranch.Crew).Count == 0,"No tactical crew");
        Check(parsed.Matching(AmbienceContext.Mission,ServiceBranch.Clone).Count == 2,"Clone context");
        Check(parsed.Matching(AmbienceContext.Deck,ServiceBranch.Bot).Count == 2,"Bot wildcard");
        Check(AmbienceCatalog.Default().Lines.Count == 22 && AmbienceCatalog.Default().InvalidLines.Count == 0,"Shipped defaults");
        Check(AmbienceCatalog.Parse("deck|crew|"+new string('x',121)).InvalidLines.Count==1,"Length bound");
        Throws<ArgumentException>(()=>AmbienceCatalog.Parse(new string('x',AmbienceCatalog.MaximumCharacters+1)));
        Throws<ArgumentException>(()=>AmbienceCatalog.Parse(string.Join("\n",Enumerable.Range(0,513).Select(i=>"deck|crew|Line "+i))));
    }

    private static void AmbienceSchedulingAndIsolation()
    {
        var defaults = AmbienceSettings.Default();
        Check(!defaults.Enabled && defaults.IntervalMs==12000 && defaults.ChanceBasisPoints==3500,"Quiet opt-in");
        var cfg = new AmbienceSettings(true,true,true,1000,10000,5000,2000);
        var catalog = AmbienceCatalog.Parse("deck|crew|Coffee.\ndeck|clone|Inspection.\nmission|clone|Equipment.\nmission|bot|Systems nominal.");
        var local = OfflineNames.Parse("fixture-channel","Alden\nRustbucket\nThird",true).Entries;
        var crew = new AmbienceActor("actor1",local[0],ServiceBranch.Crew,true);
        var clone = new AmbienceActor("actor2",local[1],ServiceBranch.Clone,true);
        var live = new AmbienceActor("actor3",Person("real-viewer"),ServiceBranch.Crew,true);
        var hidden = new AmbienceActor("actor4",local[2],ServiceBranch.Crew,false);
        var scheduler = new DefaultAmbienceDialog("fixture-channel","deck-visit",AmbienceContext.Deck,cfg,catalog);
        Check(scheduler.Evaluate(1000,true,true,null,null).Decision==AmbienceDecision.Inactive,"Twitch enabled");
        Check(scheduler.Evaluate(1000,false,false,null,null).Decision==AmbienceDecision.Unsafe,"Unsafe scene");
        Check(scheduler.Evaluate(999,false,true,null,null).Decision==AmbienceDecision.NotDue,"Interval");
        var first = scheduler.Evaluate(1000,false,true,new[]{crew,live,hidden},new FixedRoll(0));
        Check(first.Decision==AmbienceDecision.Selected && first.Message.ActorId=="actor1" &&
            first.Message.PersonnelId==local[0].ViewerId && first.Message.Text=="Coffee." &&
            first.Message.ExpiresAtMs==3000 && AmbienceMessage.Source=="DefaultAmbienceDialog","Offline only correct binding");
        Check(first.Message.CanPresent("fixture-channel","deck-visit",1500,false,true,crew),"Current binding");
        Check(!first.Message.CanPresent("fixture-channel","deck-visit",3000,false,true,crew),"Expired");
        Check(!first.Message.CanPresent("fixture-channel","deck-visit",1500,true,true,crew),"Twitch enable clears");
        Check(!first.Message.CanPresent("fixture-channel","deck-visit",1500,false,false,crew),"Unsafe clears");
        Check(!first.Message.CanPresent("fixture-channel","other-scene",1500,false,true,crew),"Scene change");
        Check(!first.Message.CanPresent("fixture-channel","deck-visit",1500,false,true,new AmbienceActor("actor1",local[1],ServiceBranch.Crew,true)),"Recycled actor");
        Check(!first.Message.CanPresent("fixture-channel","deck-visit",1500,false,true,new AmbienceActor("actor1",local[0],ServiceBranch.Crew,false)),"Invisible actor");
        Check(scheduler.Evaluate(2000,false,true,null,null).Decision==AmbienceDecision.NotDue,"Single active bubble");
        Check(scheduler.Evaluate(3000,false,true,new[]{crew},new FixedRoll(0)).Decision==AmbienceDecision.NoSpeaker,"Speaker cooldown");
        var second = scheduler.Evaluate(4000,false,true,new[]{crew,clone},new FixedRoll(0));
        Check(second.Message.ActorId=="actor2" && second.Message.Text=="Inspection.","Different eligible speaker");
        Check(scheduler.Evaluate(5000,false,true,null,null).Decision==AmbienceDecision.NotDue,"No overlap");
        Check(scheduler.Evaluate(6000,false,true,new[]{crew},new FixedRoll(0)).Message.ActorId=="actor1","Cooldown elapsed");
        Check(scheduler.Evaluate(8000,false,true,new[]{crew,crew},new FixedRoll(0)).Decision==AmbienceDecision.InvalidSnapshot,"Duplicate binding rejected");
        Check(scheduler.Evaluate(9000,false,true,new[]{live},new FixedRoll(0)).Decision==AmbienceDecision.NoSpeaker,"No synthetic speech for live viewer");
        Check(scheduler.Evaluate(10000,false,true,Enumerable.Repeat(crew,51).ToArray(),new FixedRoll(0)).Decision==AmbienceDecision.InvalidSnapshot,"Actor bound");
        var mission = new DefaultAmbienceDialog("fixture-channel","mission",AmbienceContext.Mission,cfg,catalog);
        var bot = new AmbienceActor("bot",local[2],ServiceBranch.Bot,true);
        Check(mission.Evaluate(1000,false,true,new[]{crew,bot},new FixedRoll(0)).Message.Text=="Systems nominal.","Mission bot context");
        var never = new DefaultAmbienceDialog("fixture-channel","deck",AmbienceContext.Deck,new AmbienceSettings(true,true,true,1000,0,5000,2000),catalog);
        Check(never.Evaluate(1000,false,true,new[]{crew},new FixedRoll(0)).Decision==AmbienceDecision.NoEvent,"Probability zero");
        var disabled = new DefaultAmbienceDialog("fixture-channel","deck",AmbienceContext.Deck,defaults,catalog);
        Check(disabled.Evaluate(100000,false,true,null,null).Decision==AmbienceDecision.Inactive,"Default disabled");
        var noDeck = new DefaultAmbienceDialog("fixture-channel","deck",AmbienceContext.Deck,new AmbienceSettings(true,false,true,1000,10000,5000,2000),catalog);
        Check(noDeck.Evaluate(1000,false,true,null,null).Decision==AmbienceDecision.Inactive,"Context toggle");
    }

    private static void VisibilityGatedSpeech()
    {
        var router = new VisibleSpeechRouter("fixture-channel",8000,3000);
        var a = new VisibleSpeechActor("actor-a",Person("a"));
        var b = new VisibleSpeechActor("actor-b",Person("b",alias:"a"));
        var offline = new VisibleSpeechActor("actor-local",OfflineNames.Parse("fixture-channel","Alden",true).Entries[0]);
        Check(router.ReplaceVisibility("deck",1,1000,true,new[]{a,b,offline}),"Visibility snapshot");
        Check(router.VisibleCount==2,"Only Twitch speaker targets");
        Check(router.Match("fixture-channel","a",999,1001)==null,"No previsibility history");
        Check(router.Match("foreign","a",1001,1001)==null,"Wrong channel");
        Check(router.Match("fixture-channel","a",1001,9001)==null,"Expired");
        for (int i=0;i<10000;i++)
            Check(router.Match("fixture-channel","offscreen-"+i,1001,1001)==null,"Offscreen metadata rejected");
        Check(router.PendingCount==0,"No offscreen storage");
        var ticket = router.Match("fixture-channel","a",1001,1001);
        Check(ticket!=null && ticket.ActorId=="actor-a","Match immutable ID");
        Check(!router.Offer(ticket,"command","!enlist",1001,1001),"No command speech");
        Check(!router.Offer(ticket,"markup","<b>bad</b>",1001,1001),"No markup");
        Check(router.Offer(ticket,"m1","First",1001,1001),"First");
        Check(router.Offer(ticket,"m2","Newest",1002,1002),"Replace");
        Check(!router.Offer(ticket,"late","Late",1001,1003),"No older message");
        Check(router.PendingCount==1,"Single latest per speaker");
        Check(router.ReplaceVisibility("deck",2,1010,true,new[]{a,b}),"Unchanged binding");
        Check(ReferenceEquals(ticket,router.Match("fixture-channel","a",1010,1010)),"No unnecessary visibility reset");
        var displayed = router.Drain(1010,4).Single();
        Check(displayed.Text=="Newest" && router.CanPresent(displayed,1010),"Latest only");
        Check(router.Offer(ticket,"m3","During cooldown",1020,1020),"Bounded pending");
        Check(router.Drain(1020,4).Count==0,"Cooldown");
        router.DeleteMessage("m2");
        Check(!router.CanPresent(displayed,1020),"Moderation clear");
        router.ReplaceVisibility("deck",3,1030,true,new[]{b});
        Check(router.PendingCount==0 && router.Match("fixture-channel","a",1031,1031)==null,"Offscreen clears");
        Check(!router.Offer(ticket,"m4","Old ticket",1031,1031),"Stale ticket");
        router.ReplaceVisibility("deck",4,1040,true,new[]{a,b});
        Check(router.Match("fixture-channel","a",1039,1041)==null,"No offscreen backlog on return");
        var next = router.Match("fixture-channel","a",1041,1041);
        Check(next!=null && !ReferenceEquals(ticket,next),"Fresh visibility epoch");
        Check(!router.ReplaceVisibility("deck",3,1042,true,new[]{b}),"Stale snapshot ignored");
        Check(router.Offer(next,"fresh","Fresh",1041,1041),"Fresh message");
        router.ReplaceVisibility("mission",5,1050,true,new[]{a});
        Check(router.PendingCount==0 && !router.Offer(next,"wrong-scene","Old",1051,1051),"Scene isolation");
        router.ReplaceVisibility("mission",6,1060,false,new[]{a});
        Check(router.VisibleCount==0,"Disabled clears");
        Check(!router.ReplaceVisibility("mission",7,1070,true,new[]{a,a}) && router.VisibleCount==0,"Duplicate snapshot fails closed");
        var crowded = Enumerable.Range(0,50).Select(i=>new VisibleSpeechActor("actor-"+i,Person("id-"+i))).ToArray();
        Check(router.ReplaceVisibility("deck2",8,2000,true,crowded),"Fifty targets");
        foreach (var actor in crowded)
        {
            var target=router.Match("fixture-channel",actor.Person.ViewerId,2001,2001);
            Check(router.Offer(target,"message-"+actor.ActorId,"Hello",2001,2001),"Bounded speech");
            Check(router.Offer(target,"new-"+actor.ActorId,"Latest",2002,2002),"Latest coalesced");
        }
        Check(router.PendingCount==50 && router.Drain(2003,4).Count==4,"Drain cap");
        Check(router.PendingCount==46 && router.Drain(2004,0).Count==0,"Renderer budget");
        Check(router.Drain(10002,4).Count==0 && router.PendingCount==0,"Stale pending expires");
        Check(!router.ReplaceVisibility("deck3",9,11000,true,crowded.Concat(new[]{a}).ToArray()) &&
            router.VisibleCount==0,"Over-limit snapshot rejected");
    }

    private static void BoundedAudienceRegistration()
    {
        var queue = new AudienceRegistrationQueue("fixture-channel",128,32,2000);
        Check(queue.Progress().Total==2000 && queue.Progress().Processed==0,"Known import progress");
        Check(queue.TryEnqueue(Person("foreign",channel:"other"))==RegistrationAdmission.Rejected,"Foreign rejected");
        for(int i=0;i<128;i++)
            Check(queue.TryEnqueue(Person("person-"+i))==RegistrationAdmission.Queued,"Queue capacity");
        Check(queue.TryEnqueue(Person("person-0"))==RegistrationAdmission.Coalesced,"Dedup before full");
        Check(queue.TryEnqueue(Person("person-128"))==RegistrationAdmission.Full,"Backpressure");
        var batch=queue.TakeBatch();
        Check(batch.Candidates.Count==32 && queue.Progress().Pending==128,"In-flight counted");
        Check(queue.TakeBatch()==null && ReferenceEquals(batch,queue.InFlight),"No concurrent batches");
        Check(queue.TryEnqueue(Person("person-0"))==RegistrationAdmission.Coalesced,"In-flight coalescing");
        Check(!queue.Acknowledge(batch,new[]{RegistrationOutcome.Created}) && queue.Progress().Processed==0,"No false progress");
        Check(queue.Acknowledge(batch,Enumerable.Repeat(RegistrationOutcome.Created,32).ToArray()),"Verified batch ack");
        Check(!queue.Acknowledge(batch,Enumerable.Repeat(RegistrationOutcome.Created,32).ToArray()),"Duplicate ack");
        Check(queue.Progress().Pending==96 && queue.Progress().Created==32,"Actual processed counts");
        int next=128;
        while(next<2000 || queue.Progress().Pending>0)
        {
            while(next<2000)
            {
                var result=queue.TryEnqueue(Person("person-"+next));
                if(result==RegistrationAdmission.Full) break;
                Check(result==RegistrationAdmission.Queued,"Resume same page");
                next++;
            }
            if(next==2000) queue.SealSource();
            var work=queue.TakeBatch();
            if(work==null) break;
            Check(work.Candidates.Count<=32 && queue.Progress().Pending<=128,"Bounded batches");
            Check(queue.Acknowledge(work,Enumerable.Repeat(RegistrationOutcome.Created,work.Candidates.Count).ToArray()),"Commit");
        }
        var progress=queue.Progress();
        Check(progress.Complete && progress.Admitted==2000 && progress.Processed==2000 && progress.Created==2000 &&
            progress.Pending==0 && progress.Fraction==1.0 && progress.Coalesced==2 && progress.BackpressureAttempts>0,"Two thousand eventually processed");
        Check(queue.TryEnqueue(Person("later"))==RegistrationAdmission.Closed,"Finite import sealed");
        var live=new AudienceRegistrationQueue("fixture-channel",8,4);
        Check(live.Progress().Fraction==null,"Live stream indeterminate");
        live.TryEnqueue(Person("existing"));
        live.TryEnqueue(Person("changed"));
        live.TryEnqueue(Person("denied"));
        var liveBatch=live.TakeBatch();
        Check(live.Acknowledge(liveBatch,new[]{RegistrationOutcome.Unchanged,RegistrationOutcome.Updated,RegistrationOutcome.Rejected}),"Terminal outcomes");
        Check(live.Progress().Processed==3 && live.Progress().Created==0 && live.Progress().Rejected==1 &&
            live.Progress().Unchanged==1 && live.Progress().Updated==1 && !live.Progress().Complete,"Not invented creation counts");
        Check(live.TryEnqueue(Person("existing"))==RegistrationAdmission.Queued,"Durable store handles later replay");
        Throws<ArgumentOutOfRangeException>(()=>new AudienceRegistrationQueue("fixture-channel",4097,64));
    }

    private static string TempRegistryDirectory()
    {
        string path=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"dp-fixture-"+Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    private static void DurableRegistrationAndRecovery()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            string role;
            var catalog=Catalog();
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                var first=store.ApplyBatch(new[]{Person("alden"),Person("rust"),Person("foreign",channel:"foreign")},catalog,new Random(7));
                Check(first.SequenceEqual(new[]{RegistrationOutcome.Created,RegistrationOutcome.Created,RegistrationOutcome.Rejected}),"First commit");
                role=store.Find("alden").ServiceRoleId;
                Check(store.Count==2,"Durable registry count");
            }
            long originalLength=new System.IO.FileInfo(path).Length;
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                Check(store.Count==2 && store.Find("alden").ServiceRoleId==role,"Restart role unchanged");
                var replay=store.ApplyBatch(new[]{Person("alden"),Person("rust")},catalog,new Random(99));
                Check(replay.All(v=>v==RegistrationOutcome.Unchanged),"Replay idempotent");
                Check(new System.IO.FileInfo(path).Length==originalLength,"No redundant journal append");
                var renamed=new PersonnelEntry("fixture-channel","alden","Renamed",true,"bot.fixture",tacticalAllowed:false);
                Check(store.ApplyBatch(new[]{renamed},catalog,new Random(101)).Single()==RegistrationOutcome.Updated,"Alias updated");
                Check(store.Find("alden").Alias=="Renamed" && store.Find("alden").ServiceRoleId==role &&
                    store.Find("alden").TacticalAllowed,"Admission cannot alter role/consent");
            }
            long validLength=new System.IO.FileInfo(path).Length;
            using(var stream=new System.IO.FileStream(path,System.IO.FileMode.Append,System.IO.FileAccess.Write))
            using(var writer=new System.IO.BinaryWriter(stream))
            { writer.Write(100); writer.Write(new byte[]{1,2,3}); }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                Check(store.RecoveredTailBytes==7 && store.Count==2 &&
                    store.Find("alden").Alias=="Renamed","Partial frame recovery");
                Check(new System.IO.FileInfo(path).Length==validLength,"Only incomplete suffix removed");
            }
            Throws<System.IO.InvalidDataException>(()=>{using(var wrong=PersonnelJournal.Open(path,"fixture-channel","profile-B")){}});
            Check(new System.IO.FileInfo(path).Length==validLength,"Wrong scope not overwritten");
            using(var stream=new System.IO.FileStream(path,System.IO.FileMode.Open,System.IO.FileAccess.ReadWrite))
            {
                stream.Position=stream.Length-1;
                int old=stream.ReadByte();
                stream.Position=stream.Length-1;
                stream.WriteByte((byte)(old^0xff));
            }
            Throws<System.IO.InvalidDataException>(()=>{using(var broken=PersonnelJournal.Open(path,"fixture-channel","profile-A")){}});
            Check(new System.IO.FileInfo(path).Length==validLength,"Complete corrupt frame not truncated");
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static void LargeBackgroundRegistration()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            var catalog=Catalog();
            int caller=System.Threading.Thread.CurrentThread.ManagedThreadId;
            var job=PersonnelImportJob.Start(path,"fixture-channel","profile-A",catalog,()=>
            {
                Check(System.Threading.Thread.CurrentThread.ManagedThreadId!=caller,"Source executed off caller");
                return Enumerable.Range(0,10000).Select(i=>Person("worker-"+i));
            },10000,64,12);
            var final=job.Completion.GetAwaiter().GetResult();
            Check(final.Phase==ImportPhase.Completed && final.Registration.Created==10000 &&
                final.Registration.Processed==10000 && final.Registration.Pending==0 &&
                final.RowsRead==10000 && final.PeakPending<=64 && final.Fraction==1.0,"Large committed import");
            string role;
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            { Check(store.Count==10000,"10k survives reopen"); role=store.Find("worker-5000").ServiceRoleId; }
            var replay=PersonnelImportJob.Start(path,"fixture-channel","profile-A",catalog,
                ()=>Enumerable.Range(0,10000).Select(i=>Person("worker-"+i)),10000,64,99).Completion.GetAwaiter().GetResult();
            Check(replay.Phase==ImportPhase.Completed && replay.Registration.Created==0 &&
                replay.Registration.Unchanged==10000,"Second import no duplicate creation");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            { Check(store.Count==10000 && store.Find("worker-5000").ServiceRoleId==role,"Reimport no reroll"); }
            var mixed=PersonnelImportJob.Start(path,"fixture-channel","profile-A",catalog,()=>new[]{
                Person("worker-0"),Person("worker-0"),Person("wrong",channel:"foreign"),Person("new")
            },4,4,42).Completion.GetAwaiter().GetResult();
            Check(mixed.Phase==ImportPhase.Completed && mixed.RowsRead==4 && mixed.DuplicateRows==1 &&
                mixed.AdmissionRejected==1 && mixed.Registration.Created==1 && mixed.Registration.Unchanged==1 &&
                mixed.HandledRows==4 && mixed.Fraction==1.0,"Honest skipped/duplicate counts");
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static IEnumerable<PersonnelEntry> BlockingSource(System.Threading.ManualResetEventSlim entered,
        System.Threading.ManualResetEventSlim release)
    {
        for(int i=0;i<4;i++) yield return Person("before-"+i);
        entered.Set();
        if(!release.Wait(TimeSpan.FromSeconds(15))) throw new Exception("Test release timeout");
        yield return Person("after");
    }

    private static IEnumerable<PersonnelEntry> FailingSource()
    {
        for(int i=0;i<4;i++) yield return Person("committed-"+i);
        throw new System.IO.IOException("synthetic private path should not appear");
    }

    private static void RegistrationCancellationAndSourceFailure()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        var catalog=Catalog();
        try
        {
            using(var entered=new System.Threading.ManualResetEventSlim(false))
            using(var release=new System.Threading.ManualResetEventSlim(false))
            {
                var job=PersonnelImportJob.Start(path,"fixture-channel","profile-A",catalog,
                    ()=>BlockingSource(entered,release),5,4,5);
                bool reached=entered.Wait(TimeSpan.FromSeconds(15));
                try
                {
                    Check(reached,"Worker reached blocked source after first batch");
                    Check(!job.Completion.IsCompleted,"Caller can read status during blocked input");
                    var snapshot=job.Status;
                    Check(snapshot.Phase!=ImportPhase.Completed,"No premature completion");
                    job.RequestCancel();
                }
                finally { release.Set(); }
                var result=job.Completion.GetAwaiter().GetResult();
                Check(result.Phase==ImportPhase.Canceled && result.Registration.Created==4 &&
                    result.Registration.Pending==1 && result.Fraction<1,"Cancel at batch boundary");
            }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==4 && store.Find("after")==null,"Canceled batch not persisted");
            var failed=PersonnelImportJob.Start(path,"fixture-channel","profile-A",catalog,
                FailingSource,null,4,7).Completion.GetAwaiter().GetResult();
            Check(failed.Phase==ImportPhase.Failed && failed.ErrorCode=="source-read" &&
                failed.Registration.Created==4,"Failure retains prior committed batch");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==8,"Earlier commits survive source failure");
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static void OfflineFileWorker()
    {
        string dir=TempRegistryDirectory();
        string source=System.IO.Path.Combine(dir,"offline-names.txt");
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            Check(OfflineNameFile.Read(source,"fixture-channel",true).Entries.Count==0,"Missing file empty");
            System.IO.File.WriteAllText(source,"# roster\nAlden\nalden\nRustbucket\n<invalid>\n",new System.Text.UTF8Encoding(true));
            var import=OfflineNameFile.Read(source,"fixture-channel",true);
            Check(import.Entries.Count==2 && import.DuplicateCount==1 && import.InvalidLines.Single()==5,"Actual UTF8 file");
            var job=PersonnelImportJob.Start(path,"fixture-channel","profile-A",Catalog(),
                ()=>OfflineNameFile.Read(source,"fixture-channel",true).Entries,null,4,6);
            var result=job.Completion.GetAwaiter().GetResult();
            Check(result.Phase==ImportPhase.Completed && result.TotalRows==2 && result.Registration.Created==2,"Offline worker commit");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==2 && store.Find(import.Entries[0].ViewerId).Source==PersonnelSource.Offline,"Offline namespace retained");
            System.IO.File.WriteAllBytes(source,new byte[]{0xff,0xfe,0xff});
            var failure=PersonnelImportJob.Start(path,"fixture-channel","profile-A",Catalog(),
                ()=>OfflineNameFile.Read(source,"fixture-channel",true).Entries).Completion.GetAwaiter().GetResult();
            Check(failure.Phase==ImportPhase.Failed && failure.ErrorCode=="source-read","Invalid UTF8 fails safely");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==2,"Invalid file does not erase registry");
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static HrQueryStatus AwaitHr(HrQueryWorker worker,long request)
    {
        bool ready=System.Threading.SpinWait.SpinUntil(()=>{
            var s=worker.Status;
            return s.RequestId==request&&(s.Phase==HrQueryPhase.Ready||s.Phase==HrQueryPhase.Failed);
        },TimeSpan.FromSeconds(15));
        Check(ready,"HR worker timeout");
        var result=worker.Status;
        Check(result.Phase==HrQueryPhase.Ready,"HR query failed");
        return result;
    }

    private static void IndexedHrSearchAndPaging()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            var catalog=Catalog();
            var offline=OfflineNames.Parse("fixture-channel","Crew Offline\nCrew Other",false).Entries;
            var job=PersonnelImportJob.Start(path,"fixture-channel","profile-A",catalog,()=>
                Enumerable.Range(0,9998).Select(i=>new PersonnelEntry("fixture-channel","hr-"+i,
                    "Crew "+i.ToString("D5"),true,tacticalAllowed:false)).Concat(offline),10000,64,3);
            Check(job.Completion.GetAwaiter().GetResult().Phase==ImportPhase.Completed,"HR import");
            var index=job.ReadIndex;
            Check(index!=null&&index.Count==10000&&index.EligibleCount==10000&&index.JournalRevision>0,"Committed index");
            Check(index.Find("hr-9997").Alias=="Crew 09997"&&index.Find("missing")==null,"Direct ID index");
            var presence=new HrPresence("fixture-channel","profile-A","visit",new[]{"hr-0","hr-9997",offline[0].ViewerId});
            using(var worker=new HrQueryWorker("fixture-channel","profile-A"))
            {
                var criteria=new HrCriteria(presence:presence);
                var first=AwaitHr(worker,worker.Submit(index,criteria)).Page;
                Check(first.TotalRegistered==10000&&first.TotalMatches==10000&&first.Rows.Count==50&&
                    first.NextOffset==50&&first.ExaminedForFilter==10000,"First page");
                Check(first.Rows[0].Person.ViewerId=="hr-0"&&first.Rows[0].Aboard==true,"Presence indicator");
                var second=AwaitHr(worker,worker.Submit(index,criteria,50)).Page;
                Check(second.ReusedFilter&&second.ExaminedForFilter==0&&second.Rows[0].Person.ViewerId=="hr-50"&&
                    second.PreviousOffset==0,"Page reuse without scan");
                var last=AwaitHr(worker,worker.Submit(index,criteria,int.MaxValue,50)).Page;
                Check(last.Offset==9950&&last.Rows.Count==50&&last.NextOffset==null,"Clamp stale page");
                var onShip=AwaitHr(worker,worker.Submit(index,new HrCriteria(presence:presence,presenceFilter:HrPresenceFilter.Aboard))).Page;
                Check(onShip.TotalMatches==3&&onShip.Rows.All(r=>r.Aboard==true),"Aboard only");
                var elsewhere=AwaitHr(worker,worker.Submit(index,new HrCriteria(presence:presence,presenceFilter:HrPresenceFilter.Elsewhere))).Page;
                Check(elsewhere.TotalMatches==9997&&elsewhere.Rows.All(r=>r.Aboard==false),"Elsewhere");
                var local=AwaitHr(worker,worker.Submit(index,new HrCriteria("offline",PersonnelSource.Offline,ServiceBranch.Crew))).Page;
                Check(local.TotalMatches==1&&local.ExaminedForFilter==2&&local.Rows[0].Person.Source==PersonnelSource.Offline,
                    "Smallest index and case-insensitive substring");
                long final=0;
                for(int i=0;i<300;i++)
                    final=worker.Submit(index,new HrCriteria(i==299?"09997":"not-found-"+i));
                var latest=AwaitHr(worker,final);
                Check(latest.Page.TotalMatches==1&&latest.Page.Rows.Single().Person.ViewerId=="hr-9997","Latest search wins");
                var invalid=new HrPresence("fixture-channel","foreign","visit",new[]{"hr-0"});
                Throws<ArgumentException>(()=>worker.Submit(index,new HrCriteria(presence:invalid)));
                Throws<ArgumentOutOfRangeException>(()=>worker.Submit(index,criteria,0,101));
                worker.Dispose();
                Check(worker.Status.Phase==HrQueryPhase.Closed&&worker.Status.Page==null,"Close clears");
                Throws<ObjectDisposedException>(()=>worker.Submit(index,criteria));
            }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                store.ApplyBatch(new[]{new PersonnelEntry("fixture-channel","hr-0","Renamed",true)},catalog,new Random(9));
                var newer=store.CreateReadIndex(catalog);
                Check(index.Find("hr-0").Alias=="Crew 00000"&&newer.Find("hr-0").Alias=="Renamed"&&
                    newer.JournalRevision>index.JournalRevision,"Immutable revisions");
                using(var worker=new HrQueryWorker("fixture-channel","profile-A"))
                {
                    var criteria=new HrCriteria("Renamed");
                    Check(AwaitHr(worker,worker.Submit(index,criteria)).Page.TotalMatches==0,"Old snapshot");
                    var updated=AwaitHr(worker,worker.Submit(newer,criteria)).Page;
                    Check(updated.TotalMatches==1&&!updated.ReusedFilter,"New revision invalidates cache");
                }
            }
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static void HrWhileImporting()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            using(var entered=new System.Threading.ManualResetEventSlim(false))
            using(var release=new System.Threading.ManualResetEventSlim(false))
            {
                var job=PersonnelImportJob.Start(path,"fixture-channel","profile-A",Catalog(),
                    ()=>BlockingSource(entered,release),5,4,5);
                bool reached=entered.Wait(TimeSpan.FromSeconds(15));
                try
                {
                    Check(reached&&!job.Completion.IsCompleted,"Import still active");
                    var snapshot=job.ReadIndex;
                    Check(snapshot!=null&&snapshot.Count==4,"Committed intermediate index");
                    using(var worker=new HrQueryWorker("fixture-channel","profile-A"))
                    {
                        var page=AwaitHr(worker,worker.Submit(snapshot,new HrCriteria("before"))).Page;
                        Check(page.TotalMatches==4&&!job.Completion.IsCompleted,"HR works without waiting on locked journal");
                    }
                }
                finally { release.Set(); }
                Check(job.Completion.GetAwaiter().GetResult().Phase==ImportPhase.Completed&&job.ReadIndex.Count==5,
                    "Final index catches up");
            }
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static PreferenceCommand Pref(string viewer,string op,long revision,PreferenceAction action,
        string role=null,string receipt=null,int quote=0,int verified=0,string profile="profile-A") =>
        new PreferenceCommand("fixture-channel",profile,viewer,op,revision,action,role,
            receipt==null?null:"fixture-provider",receipt,quote,verified);

    private static void DurablePersonnelPreferences()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            var catalog=Catalog();
            var local=OfflineNames.Parse("fixture-channel","Local",true).Entries.Single();
            PersonnelReadIndex initial;
            var crew=Pref("alden","crew",1,PreferenceAction.ChooseCrew);
            var swap=Pref("alden","swap",2,PreferenceAction.VerifiedTransfer,"bot.fixture","receipt-1",100,100);
            var retire=Pref("alden","retire",3,PreferenceAction.Retire);
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                store.ApplyBatch(new[]{Person("alden"),Person("other"),local},catalog,new Random(11));
                initial=store.CreateReadIndex(catalog);
                Check(initial.FindPreference("alden").Revision==1,"Legacy registration revision");
                Check(store.ApplyPreference(crew)==PreferenceOutcome.Applied,"Free crew");
                Check(store.ApplyPreference(crew)==PreferenceOutcome.Duplicate,"Free duplicate");
                Check(store.ApplyPreference(Pref("alden","crew",2,PreferenceAction.Retire))==PreferenceOutcome.Conflict,"Operation collision");
                Check(store.ApplyPreference(Pref("alden","wrong-cost",2,PreferenceAction.VerifiedTransfer,
                    "bot.fixture","cost",100,99),catalog)==PreferenceOutcome.Rejected,"Exact verified cost");
                Check(store.ApplyPreference(Pref("alden","unavailable",2,PreferenceAction.VerifiedTransfer,
                    "bot.missing","missing",100,100),catalog)==PreferenceOutcome.ReconciliationRequired,"Unavailable paid target");
                Check(store.ApplyPreference(swap,catalog)==PreferenceOutcome.Applied,"Transfer committed");
                Check(store.FindPreference("alden").Person.ServiceRoleId=="bot.fixture"&&
                    store.FindPreference("alden").Revision==3,"Role and revision");
                Check(store.ApplyPreference(retire)==PreferenceOutcome.Applied,"Retired");
                Check(store.ApplyBatch(new[]{Person("alden",alias:"Stale chat")},catalog,new Random(22)).Single()==RegistrationOutcome.Rejected,
                    "Chat cannot revive");
                Check(store.ApplyPreference(Pref(local.ViewerId,"local-role",1,PreferenceAction.SetOfflineRole,"clone.fixture"),catalog)==PreferenceOutcome.Applied,
                    "Offline free role");
                Check(store.ApplyPreference(Pref(local.ViewerId,"local-paid",2,PreferenceAction.VerifiedTransfer,
                    "bot.fixture","local-paid",100,100),catalog)==PreferenceOutcome.ReconciliationRequired,"Offline paid rejected");
            }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                var state=store.FindPreference("alden");
                Check(state.Revision==4&&!state.Person.Eligible&&!state.Person.TacticalAllowed&&
                    state.Person.ServiceRoleId=="bot.fixture","Retirement and role survive restart");
                Check(store.ApplyPreference(swap,catalog)==PreferenceOutcome.Duplicate,"Paid receipt survives restart");
                Check(store.ApplyPreference(retire)==PreferenceOutcome.Duplicate,"Retire receipt survives restart");
                Check(store.ApplyPreference(Pref("other","reused",1,PreferenceAction.VerifiedTransfer,
                    "bot.fixture","receipt-1",100,100),catalog)==PreferenceOutcome.Conflict,"Receipt cannot be reused");
                Check(store.ApplyPreference(Pref("alden","stale-swap",3,PreferenceAction.VerifiedTransfer,
                    "clone.fixture","receipt-2",100,100),catalog)==PreferenceOutcome.ReconciliationRequired,"Stale paid receipt");
                Check(store.ApplyPreference(Pref("alden","stale-free",3,PreferenceAction.AllowTactical))==PreferenceOutcome.Stale,"Stale free command");
                Check(store.ApplyPreference(Pref("alden","foreign",4,PreferenceAction.Reenlist,profile:"foreign"))==PreferenceOutcome.Rejected,"Profile scope");
                Check(store.FindPreference(local.ViewerId).Person.ServiceRoleId=="clone.fixture","Offline role persisted");
                var inactive=store.CreateReadIndex(catalog);
                using(var worker=new HrQueryWorker("fixture-channel","profile-A"))
                {
                    var page=AwaitHr(worker,worker.Submit(inactive,new HrCriteria(eligibility:HrEligibilityFilter.Inactive))).Page;
                    Check(page.Rows.Count==1&&page.Rows[0].Person.ViewerId=="alden"&&page.Rows[0].PreferenceRevision==4,"HR retired filter and revision");
                }
                Check(initial.FindPreference("alden").Revision==1&&initial.Find("alden").Eligible,"Old index immutable");
                Check(store.ApplyPreference(Pref("alden","reenlist",4,PreferenceAction.Reenlist))==PreferenceOutcome.Applied,"Explicit re-enlist");
                state=store.FindPreference("alden");
                Check(state.Person.Eligible&&!state.Person.TacticalAllowed&&state.Revision==5,"Reenlist does not restore combat consent");
                Check(store.ApplyPreference(Pref("alden","consent",5,PreferenceAction.AllowTactical))==PreferenceOutcome.Applied,"Explicit combat opt-in");
                Check(store.ApplyBatch(new[]{Person("alden",alias:"Renamed")},catalog,new Random(45)).Single()==RegistrationOutcome.Updated,
                    "Alias update");
                Check(store.FindPreference("alden").Revision==6&&store.Find("alden").ServiceRoleId=="bot.fixture","Rename preserves quote");
                Check(store.ApplyPreference(Pref("alden","withdraw",6,PreferenceAction.DisallowTactical))==PreferenceOutcome.Applied,
                    "Withdraw consent");
            }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                var state=store.FindPreference("alden");
                Check(state.Revision==7&&state.Person.Eligible&&!state.Person.TacticalAllowed&&state.Person.Alias=="Renamed",
                    "Mixed registration/transaction frames replay");
                Check(!catalog.CanBindTactical(state.Person,"bot.fixture",ServiceBranch.Bot),"No tactical binding after withdrawal");
                Check(store.ApplyPreference(swap,catalog)==PreferenceOutcome.Duplicate&&store.FindPreference("alden").Revision==7,
                    "Old receipt cannot undo newer decisions");
            }
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static void PreferenceJournalInterruptedFrame()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        try
        {
            var catalog=Catalog();
            long before,after;
            var command=Pref("alden","retire",1,PreferenceAction.Retire);
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                store.ApplyBatch(new[]{Person("alden")},catalog,new Random(10));
                before=new System.IO.FileInfo(path).Length;
                Check(store.ApplyPreference(command)==PreferenceOutcome.Applied,"Append preference frame");
                after=new System.IO.FileInfo(path).Length;
            }
            Check(after>before+1,"Frame appended");
            // Synthetic interrupted write: truncate only fixture's final frame.
            using(var f=new System.IO.FileStream(path,System.IO.FileMode.Open,System.IO.FileAccess.Write))
                f.SetLength(after-1);
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                Check(store.RecoveredTailBytes==after-before-1&&store.FindPreference("alden").Revision==1&&store.Find("alden").Eligible,
                    "Incomplete preference frame never partially applies");
                Check(store.ApplyPreference(command)==PreferenceOutcome.Applied,"Retry after known incomplete frame");
            }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(!store.Find("alden").Eligible&&store.FindPreference("alden").Revision==2&&
                    store.ApplyPreference(command)==PreferenceOutcome.Duplicate,"Reconciled receipt");
        }
        finally { System.IO.Directory.Delete(dir,true); }
    }

    private static RegistryWorkerStatus AwaitRegistry(RegistryCoordinator worker,Func<RegistryWorkerStatus,bool> predicate)
    {
        bool ready=System.Threading.SpinWait.SpinUntil(()=>predicate(worker.Status)||
            worker.Status.Phase==RegistryWorkerPhase.Failed,TimeSpan.FromSeconds(20));
        Check(ready,"Registry worker timeout");
        Check(worker.Status.Phase!=RegistryWorkerPhase.Failed,"Registry worker failed");
        return worker.Status;
    }

    private static RegistryCommandResult AwaitCommand(RegistryCommandTicket ticket)
    {
        Check(System.Threading.SpinWait.SpinUntil(()=>ticket.Result.Terminal,TimeSpan.FromSeconds(20)),"Command timeout");
        return ticket.Result;
    }

    private static void ConcurrentRegistryCommandsAndRegistration()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                store.ApplyBatch(new[]{Person("alden")},Catalog(),new Random(2));
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-A",Catalog(),128,16,8,7);
            Check(worker.SetRegistrationPaused(true),"Pause routine registration");
            AwaitRegistry(worker,s=>s.Phase==RegistryWorkerPhase.Running&&s.RegistrationPaused);
            Check(worker.ReadIndex.Find("alden")!=null,"Opened committed snapshot");
            for(int i=0;i<127;i++)
                Check(worker.TryRegister(Person("background-"+i))==RegistrationAdmission.Queued,"Paused admission");
            Check(worker.TryRegister(Person("alden",alias:"Ordinary chat"))==RegistrationAdmission.Queued,"Old chat queued");
            Check(worker.TryRegister(Person("overflow"))==RegistrationAdmission.Full,"Routine capacity");
            Check(worker.TryRegister(Person("background-0"))==RegistrationAdmission.Coalesced,"Routine duplicate");
            RegistryCommandTicket ticket;
            Check(worker.TrySubmit(Pref("alden","paid-disabled",1,PreferenceAction.VerifiedTransfer,
                "bot.fixture","receipt",100,100),out ticket)==CommandAdmission.Rejected&&ticket==null,"Paid path disabled");
            var command=Pref("alden","retire-live",1,PreferenceAction.Retire);
            Check(worker.TrySubmit(command,out ticket)==CommandAdmission.Queued,"Separate command lane");
            var retired=AwaitCommand(ticket);
            Check(retired.Phase==CommandPhase.Completed&&retired.Outcome==PreferenceOutcome.Applied&&
                !retired.Current.Person.Eligible&&retired.Current.Revision==2,"Retirement processed");
            var paused=AwaitRegistry(worker,s=>s.CommandsCompleted==1&&s.Registration.Pending==128);
            Check(paused.Registration.Processed==0&&paused.RegistrationPaused,"Command completed while registration paused/full");
            Check(worker.TrySubmit(command,out ticket)==CommandAdmission.Queued,"Replay admitted");
            Check(AwaitCommand(ticket).Outcome==PreferenceOutcome.Duplicate,"Journal dedup");
            Check(worker.SetRegistrationPaused(false),"Resume");
            AwaitRegistry(worker,s=>s.Registration.Processed==128&&s.Registration.Pending==0);
            worker.RequestStop();
            Check(worker.TryRegister(Person("late"))==RegistrationAdmission.Closed,"Stop closes admission");
            Check(worker.TrySubmit(Pref("alden","late",2,PreferenceAction.Reenlist),out ticket)==CommandAdmission.Closed,"Stop closes commands");
            Check(worker.Completion.GetAwaiter().GetResult()==RegistryWorkerPhase.Stopped,"Graceful stop");
            Check(worker.Status.Registration.Created==127&&worker.Status.Registration.Rejected==1&&
                worker.Status.PeakRegistrationPending==128&&worker.ReadIndex.Count==128,"No retired reactivation or duplicate spawn");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(!store.Find("alden").Eligible&&store.FindPreference("alden").Revision==2&&
                    store.ApplyPreference(command)==PreferenceOutcome.Duplicate,"Retirement durable");
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    private static void RegistryCoordinatorBurstAndDrain()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-A",Catalog(),128,32,16,41);
            for(int i=0;i<2000;i++)
            {
                var person=Person("burst-"+i);
                RegistrationAdmission result=RegistrationAdmission.Full;
                Check(System.Threading.SpinWait.SpinUntil(()=>{
                    result=worker.TryRegister(person);
                    return result!=RegistrationAdmission.Full;
                },TimeSpan.FromSeconds(20)),"Burst admission timeout");
                Check(result==RegistrationAdmission.Queued,"Burst admitted");
            }
            worker.RequestStop();
            Check(worker.Completion.GetAwaiter().GetResult()==RegistryWorkerPhase.Stopped,"Drain completed");
            var status=worker.Status;
            Check(status.Registration.Processed==2000&&status.Registration.Created==2000&&
                status.Registration.Pending==0&&status.PeakRegistrationPending<=128,"Bounded burst persisted");
            Check(worker.ReadIndex.Count==2000&&worker.ReadIndex.JournalRevision==status.CommittedRevision,"Final index");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==2000,"No records lost during orderly drain");
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    private static void RegistryCoordinatorScopeFailure()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                store.ApplyBatch(new[]{Person("original")},Catalog(),new Random(1));
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-B",Catalog(),8,4,4,5);
            RegistryCommandTicket ticket;
            var admission=worker.TrySubmit(Pref("original","wrong-scope",1,PreferenceAction.Retire,profile:"profile-B"),out ticket);
            Check(worker.Completion.GetAwaiter().GetResult()==RegistryWorkerPhase.Failed&&
                worker.Status.ErrorCode=="registry-open","Wrong scope fails closed");
            if(admission==CommandAdmission.Queued)
                Check(ticket.Result.Phase==CommandPhase.NotExecuted,"Accepted queued command explicitly not executed");
            else Check(admission==CommandAdmission.Closed,"Closed before admission");
            Check(worker.TryRegister(Person("new"))==RegistrationAdmission.Closed&&worker.ReadIndex==null,"No fake state");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==1&&store.Find("original").Eligible,"Original registry preserved");
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    private static void ChatIntakeMetadataAndVisibility()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                store.ApplyBatch(new[]{Person("visible")},Catalog(),new Random(5));
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-A",Catalog(),8,4,4,8);
            worker.SetRegistrationPaused(true);
            AwaitRegistry(worker,s=>s.Phase==RegistryWorkerPhase.Running&&s.RegistrationPaused);
            var intake=new TwitchChatIntake(worker,true,metadataCapacity:2);
            var permission=new ChatPermissions(true,false,true,true);
            intake.SetEnabled(true,1000);
            var actor=new VisibleSpeechActor("actor",worker.ReadIndex.Find("visible"));
            Check(intake.ReplaceVisibility("deck",1,1000,true,new[]{actor}),"Visibility established");
            int reads=0,moderations=0;
            Func<string> body=()=>{reads++;return "Hello crew.";};
            Func<string,bool> moderation=_=>{moderations++;return true;};
            for(int i=0;i<10000;i++)
            {
                string viewer="offscreen-"+i;
                var routed=intake.Receive(new TwitchChatMetadata("fixture-channel",null,viewer,"Crew","m-"+i,1001),
                    permission,1001,body,moderation);
                Check(routed.AcceptedHeader&&!routed.SpeechQueued,"Offscreen no dialogue");
            }
            Check(reads==0&&moderations==0&&intake.PendingSpeech==0&&intake.MetadataCacheCount==2,
                "No offscreen body processing and bounded admission cache");
            var known=intake.Receive(new TwitchChatMetadata("fixture-channel",null,"visible","visible","visible1",1002),
                permission,1002,body,moderation);
            Check(known.Metadata==MetadataDisposition.Known&&known.SpeechQueued&&reads==1&&moderations==1,
                "Known visible viewer, no redundant registration");
            var duplicate=intake.Receive(new TwitchChatMetadata("fixture-channel",null,"visible","visible","visible1",1002),
                permission,1003,body,moderation);
            Check(!duplicate.SpeechQueued&&reads==1,"Duplicate drops before text");
            var displayed=intake.Drain(1004,4).Single();
            Check(intake.CanPresent(displayed,1004)&&displayed.Target.ViewerId=="visible","Correct rendered identity");
            intake.DeleteMessage("visible1",1005);
            Check(!intake.CanPresent(displayed,1005),"Delete clears delivered speech");
            intake.DeleteMessage("deleted-before",1006);
            Check(!intake.Receive(new TwitchChatMetadata("fixture-channel",null,"visible","visible","deleted-before",1007),
                permission,1007,body,moderation).SpeechQueued&&reads==1,"Deletion before arrival");
            Check(!intake.Receive(new TwitchChatMetadata("fixture-channel","foreign","visible","visible","foreign",1008),
                permission,1008,body,moderation).AcceptedHeader,"Shared chat scope");
            Check(intake.ReplaceVisibility("deck",2,1010,true,Array.Empty<VisibleSpeechActor>()),"Hide");
            Check(!intake.Receive(new TwitchChatMetadata("fixture-channel",null,"visible","visible","hidden",1011),
                permission,1011,body,moderation).SpeechQueued&&reads==1,"Hidden no text");
            Check(intake.ReplaceVisibility("deck",3,1012,true,new[]{actor}),"Return");
            Check(!intake.Receive(new TwitchChatMetadata("fixture-channel",null,"visible","visible","old-window",1011),
                permission,1013,body,moderation).SpeechQueued&&reads==1,"No old-window speech");
            intake.SetEnabled(false,1014);
            Check(!intake.Receive(new TwitchChatMetadata("fixture-channel",null,"visible","visible","disabled",1015),
                permission,1015,body,moderation).AcceptedHeader,"Disabled");
            worker.RequestStop();
            Check(worker.Completion.GetAwaiter().GetResult()==RegistryWorkerPhase.Stopped,"Metadata drain");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==3&&store.Find("offscreen-0")!=null&&
                    !store.Find("offscreen-0").TacticalAllowed,"Only bounded admitted identities; no implicit combat consent");
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    private static void ChatExplicitCommandsAndPriorityEnlistment()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                store.ApplyBatch(new[]{Person("registered")},Catalog(),new Random(5));
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-A",Catalog(),4,2,8,3);
            worker.SetRegistrationPaused(true);
            AwaitRegistry(worker,s=>s.Phase==RegistryWorkerPhase.Running&&s.RegistrationPaused);
            for(int i=0;i<4;i++)Check(worker.TryRegister(Person("routine-"+i))==RegistrationAdmission.Queued,"Fill routine lane");
            var intake=new TwitchChatIntake(worker,false,true);
            var permission=new ChatPermissions(true,false,true,true);
            intake.SetEnabled(true,1000);
            Func<string,string,string,long,ChatIntakeResult> send=(viewer,id,body,time)=>
                intake.Receive(new TwitchChatMetadata("fixture-channel",null,viewer,viewer,id,time,true),
                    permission,time,()=>body,_=>true);
            var enlist=send("new","join","!enlist",1001);
            Check(enlist.Command==ChatCommandDisposition.Queued&&enlist.Ticket!=null,"Priority enlist");
            var created=AwaitCommand(enlist.Ticket);
            Check(created.Phase==CommandPhase.Completed&&created.EnrollmentOutcome==RegistrationOutcome.Created&&
                created.Current.Person.ServiceRoleId=="crew"&&!created.Current.Person.TacticalAllowed,"Enrollment no implied combat");
            Check(send("new","join","!enlist",1002).Command==ChatCommandDisposition.Duplicate,"Event replay");
            var retired=send("registered","retire","!retire",1003);
            Check(retired.Command==ChatCommandDisposition.Queued,"Retire queued");
            Check(AwaitCommand(retired.Ticket).Outcome==PreferenceOutcome.Applied,"Retire committed");
            Check(send("registered","retire","!retire",1004).Command==ChatCommandDisposition.Duplicate,"Retire replay");
            var noRevive=send("registered","again","!enlist",1005);
            Check(AwaitCommand(noRevive.Ticket).EnrollmentOutcome==RegistrationOutcome.Rejected,"Enlist cannot revive retired");
            Check(send("registered","combat","!combat on",1006).Command==ChatCommandDisposition.Rejected,"Combat policy");
            Check(send("registered","arbitrary","!spawn arbitrary",1007).Command==ChatCommandDisposition.Unknown,"No arbitrary commands");
            var missing=send("missing","missing-retire","!retire",1008);
            Check(missing.Command==ChatCommandDisposition.Queued&&AwaitCommand(missing.Ticket).Outcome==PreferenceOutcome.Applied&&
                worker.ParticipationFor("missing")==ParticipationMode.Retired,"Unregistered retirement committed without roster row");
            Check(worker.ReadIndex!=null,"Index available");
            intake.ReplaceVisibility("deck",1,1010,true,new[]{new VisibleSpeechActor("actor",worker.ReadIndex.Find("registered"))});
            // The actual policy must exclude retired actors; use separate fresh visible
            // fixture for prefix behavior, not a stale retired binding.
            intake.ReplaceVisibility("deck",2,1011,true,new[]{new VisibleSpeechActor("actor-new",created.Current.Person)});
            int plainReads=0;
            var plain=intake.Receive(new TwitchChatMetadata("fixture-channel",null,"new","new","ordinary",1012),
                permission,1012,()=>{plainReads++;return "No prefix";},_=>true);
            Check(!plain.SpeechQueued&&plainReads==0,"Prefix mode");
            Check(send("new","say","!say Ready.",1013).SpeechQueued,"Explicit local speech");
            Check(intake.Drain(1014,4).Single().Text=="Ready.","Prefix stripped");
            var status=AwaitRegistry(worker,s=>s.CommandsCompleted>=3&&s.Registration.Pending==4);
            Check(status.Registration.Processed==0,"Commands independent of paused ordinary work");
            worker.RequestStop();
            Check(worker.Completion.GetAwaiter().GetResult()==RegistryWorkerPhase.Stopped,"Drain");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                Check(store.Count==6&&!store.Find("registered").Eligible&&store.Find("new").Eligible,"Durable command results");
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    private static void AutomaticParticipationAndRestrictions()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            var catalog=Catalog();
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-A",catalog,8,4,8,5);
            worker.SetRegistrationPaused(true);
            AwaitRegistry(worker,s=>s.Phase==RegistryWorkerPhase.Running&&s.RegistrationPaused);
            // Automatic recruitment is the enabled intake's default; operator
            // permission allows tactical pools without a per-viewer command.
            var intake=new TwitchChatIntake(worker);
            var policy=new ChatPermissions(true,true,true,true);
            intake.SetEnabled(true,1000);
            Func<string,string,string,long,bool,ChatIntakeResult> send=(viewer,id,line,time,command)=>
                intake.Receive(new TwitchChatMetadata("fixture-channel",null,viewer,viewer,id,time,command),
                    policy,time,()=>line,_=>true);
            Check(send("auto","a","ordinary",1001,false).Registration==RegistrationAdmission.Queued,"No manual opt-in required");
            Check(send("before-retire","b","ordinary",1002,false).Registration==RegistrationAdmission.Queued,"Pending registration");
            Check(send("before-crew","c","ordinary",1003,false).Registration==RegistrationAdmission.Queued,"Pending crew registration");
            var retired=send("before-retire","retire","!retire",1004,true);
            Check(retired.Command==ChatCommandDisposition.Queued&&
                worker.ParticipationFor("before-retire")==ParticipationMode.Retired,"Pending restriction gates selection");
            Check(AwaitCommand(retired.Ticket).Outcome==PreferenceOutcome.Applied&&
                retired.Ticket.Result.Current==null,"ID-only exclusion before registration");
            var crew=send("before-crew","crew","!crew",1005,true);
            Check(crew.Command==ChatCommandDisposition.Queued&&
                AwaitCommand(crew.Ticket).Outcome==PreferenceOutcome.Applied,"Crew-only before registration");
            Check(worker.ParticipationFor("before-crew")==ParticipationMode.CrewOnly,"Crew-only gate");
            Check(send("before-retire","later","ordinary",1006,false).Metadata==MetadataDisposition.Rejected,"Retired metadata refused");
            Check(worker.ReadIndex.Count==0,"Private markers not registered people");
            worker.RequestStop();
            Check(worker.Completion.GetAwaiter().GetResult()==RegistryWorkerPhase.Stopped,"Drained");
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                Check(store.Count==2&&store.Find("before-retire")==null&&
                    store.ParticipationFor("before-retire")==ParticipationMode.Retired,"Retirement survives restart without row");
                var auto=store.Find("auto");
                var aboard=store.Find("before-crew");
                Check(auto.TacticalAllowed&&ParticipationPolicy.CanNameEnemy(auto,true)&&
                    !ParticipationPolicy.CanNameEnemy(auto,false),"Automatic policy and independent enemy toggle");
                Check(aboard.Eligible&&aboard.ServiceRoleId=="crew"&&!aboard.TacticalAllowed&&
                    ParticipationPolicy.CanAppearAboard(aboard)&&!ParticipationPolicy.CanNameCombatant(aboard)&&
                    !ParticipationPolicy.CanNameEnemy(aboard,true),"Crew-only excluded from every combat pool");
                Check(store.ApplyBatch(new[]{Person("before-retire")},catalog,new Random(8)).Single()==RegistrationOutcome.Rejected,
                    "New admission cannot bypass tombstone");
                Check(store.ApplyPreference(Pref("before-retire","resume",0,PreferenceAction.ResumeCrew))==PreferenceOutcome.Applied,
                    "Explicit re-enlistment changes marker");
                Check(store.ApplyBatch(new[]{Person("before-retire")},catalog,new Random(9)).Single()==RegistrationOutcome.Created&&
                    store.Find("before-retire").ServiceRoleId=="crew"&&!store.Find("before-retire").TacticalAllowed,
                    "Explicit resume begins as crew");
                var suppress=Pref("auto","retire-known",0,PreferenceAction.RetireAll);
                Check(store.ApplyPreference(suppress)==PreferenceOutcome.Applied&&
                    store.ApplyPreference(suppress)==PreferenceOutcome.Duplicate,"Retire idempotent");
                Check(!ParticipationPolicy.CanAppearAboard(store.Find("auto"))&&
                    !ParticipationPolicy.CanNameEnemy(store.Find("auto"),true),"Retired excluded everywhere");
                Check(store.ApplyPreference(Pref("auto","crew-after-retire",0,PreferenceAction.CrewOnly))==PreferenceOutcome.Applied&&
                    store.ParticipationFor("auto")==ParticipationMode.Retired,"Crew command cannot undo retirement");
            }
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
            {
                Check(store.ParticipationFor("auto")==ParticipationMode.Retired&&
                    store.ParticipationFor("before-retire")==ParticipationMode.CrewOnly&&
                    store.ParticipationFor("before-crew")==ParticipationMode.CrewOnly,"Restriction replay");
                Check(store.ApplyPreference(Pref("auto","retire-known",0,PreferenceAction.RetireAll))==PreferenceOutcome.Duplicate,
                    "Durable replay protection");
            }
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    internal sealed class TwitchHttpFixture : System.Net.Http.HttpMessageHandler
    {
        public int Calls;
        public int Refreshes;
        protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,System.Threading.CancellationToken cancellation)
        {
            Calls++;
            string path=request.RequestUri.AbsolutePath;
            string json;
            var status=System.Net.HttpStatusCode.OK;
            if(path=="/oauth2/device")
            {
                string body=await request.Content.ReadAsStringAsync();
                Check(body.Contains("client_id=fixture-client")&&body.Contains("scopes=user%3Aread%3Achat")&&
                    !body.Contains("client_secret"),"Public device request");
                json="{\"device_code\":\"fixture-device\",\"verification_uri\":\"https://www.twitch.tv/activate?device-code=FIXTURE\",\"expires_in\":60,\"interval\":1}";
            }
            else if(path=="/oauth2/token")
            {
                string body=await request.Content.ReadAsStringAsync();
                Check(!body.Contains("client_secret"),"No secret in token request");
                if(body.Contains("grant_type=refresh_token"))
                {
                    Refreshes++;
                    Check(body.Contains("refresh_token=fixture-refresh"),"Refresh token");
                    json="{\"access_token\":\"fixture-access2\",\"refresh_token\":\"fixture-refresh2\",\"expires_in\":14400}";
                }
                else
                {
                    Check(body.Contains("device_code=fixture-device")&&body.Contains("scopes=user%3Aread%3Achat"),"Device exchange");
                    json="{\"access_token\":\"fixture-access\",\"refresh_token\":\"fixture-refresh\",\"expires_in\":14400}";
                }
            }
            else if(path=="/oauth2/validate")
            {
                Check(request.Headers.Authorization.Scheme=="OAuth"&&request.Headers.Authorization.Parameter.StartsWith("fixture-access"),
                    "Validation authorization");
                json="{\"client_id\":\"fixture-client\",\"user_id\":\"fixture-channel\",\"scopes\":[\"user:read:chat\"],\"expires_in\":14000}";
            }
            else if(path=="/oauth2/revoke")
            {
                Check((await request.Content.ReadAsStringAsync()).Contains("token=fixture-access2"),"Revocation");
                json="{}";
            }
            else throw new Exception("Unexpected endpoint");
            return new System.Net.Http.HttpResponseMessage(status){Content=new System.Net.Http.StringContent(json)};
        }
    }

    private static void TwitchDeviceAuthorizationTransport()
    {
        var ct=System.Threading.CancellationToken.None;
        using(var handler=new TwitchHttpFixture())
        using(var api=new TwitchApi("fixture-client",handler))
        {
            var grant=api.BeginAuthorizationAsync(ct).GetAwaiter().GetResult();
            Check(grant.PrivateVerificationUri.Host=="www.twitch.tv"&&grant.PollIntervalSeconds==1,"Browser authorization");
            var session=api.CompleteAuthorizationAsync(grant,"fixture-channel",ct).GetAwaiter().GetResult();
            Check(session.UserId=="fixture-channel"&&session.ExpiresAt>DateTimeOffset.UtcNow,"Verified session");
            Throws<TwitchApiException>(()=>api.CompleteAuthorizationAsync(grant,"fixture-channel",ct).GetAwaiter().GetResult());
            var rotated=api.RefreshAsync(session,ct).GetAwaiter().GetResult();
            Throws<TwitchApiException>(()=>api.RefreshAsync(session,ct).GetAwaiter().GetResult());
            Check(handler.Refreshes==1,"Refresh cannot be replayed");
            api.RevokeAsync(rotated,ct).GetAwaiter().GetResult();
        }
    }

    private static void TwitchWireChatDispatch()
    {
        string dir=TempRegistryDirectory();
        string path=System.IO.Path.Combine(dir,"registry.bin");
        RegistryCoordinator worker=null;
        try
        {
            using(var store=PersonnelJournal.Open(path,"fixture-channel","profile-A"))
                store.ApplyBatch(new[]{Person("visible")},Catalog(),new Random(5));
            worker=RegistryCoordinator.Start(path,"fixture-channel","profile-A",Catalog(),8,4,8,5);
            AwaitRegistry(worker,s=>s.Phase==RegistryWorkerPhase.Running);
            var intake=new TwitchChatIntake(worker);
            intake.SetEnabled(true,1000);
            intake.ReplaceVisibility("deck",1,1000,true,new[]{new VisibleSpeechActor("actor",worker.ReadIndex.Find("visible"))});
            var utc=DateTimeOffset.Parse("2026-12-03T12:00:00Z");
            Func<string,string,string,string,byte[]> frame=(type,viewer,body,stamp)=>
                System.Text.Encoding.UTF8.GetBytes("{\"metadata\":{\"message_type\":\"notification\",\"message_timestamp\":\""+stamp+
                "\",\"subscription_type\":\""+type+"\",\"subscription_version\":\"1\"},\"payload\":{\"subscription\":{\"type\":\""+type+
                "\",\"version\":\"1\",\"condition\":{\"broadcaster_user_id\":\"fixture-channel\",\"user_id\":\"fixture-channel\"}},\"event\":{\"broadcaster_user_id\":\"fixture-channel\",\"chatter_user_id\":\""+
                viewer+"\",\"chatter_user_name\":\""+viewer+"\",\"message_id\":\"message-"+viewer+"\",\"target_user_id\":\""+viewer+"\",\"message\":{\"text\":\""+body+"\"}}}}");
            Func<TwitchChatMetadata,ChatPermissions> policy=_=>new ChatPermissions(true,true,true,true);
            var routed=TwitchEventDispatch.Dispatch(frame("channel.chat.message","visible","Hello.","2026-12-03T12:00:00Z"),intake,utc,1001,policy,_=>true);
            Check(routed.SpeechQueued&&intake.Drain(1001,4).Single().Text=="Hello.","Actual wire JSON routed");
            var command=TwitchEventDispatch.Dispatch(frame("channel.chat.message","recruit","!enlist","2026-12-03T12:00:00Z"),intake,utc,1002,policy,_=>true);
            Check(command.Command==ChatCommandDisposition.Queued&&AwaitCommand(command.Ticket).EnrollmentOutcome==RegistrationOutcome.Created,"Wire enlist");
            TwitchEventDispatch.Dispatch(frame("channel.chat.message_delete","visible","","2026-12-03T12:00:00Z"),intake,utc,1003,policy,_=>true);
            var stale=TwitchEventDispatch.Dispatch(frame("channel.chat.message","stale","Hi","2026-12-03T11:59:00Z"),intake,utc,1004,policy,_=>true);
            Check(stale==null,"Old network event not made fresh");
            Throws<TwitchApiException>(()=>TwitchEventDispatch.Dispatch(new byte[TwitchEventDispatch.MaximumFrameBytes+1],intake,utc,1005,policy,_=>true));
        }
        finally
        {
            if(worker!=null){worker.RequestStop();worker.Completion.GetAwaiter().GetResult();}
            System.IO.Directory.Delete(dir,true);
        }
    }

    private static int Main()
    {
        var cases = new Action[] { CrewCapAndEligibility, CrewSamplingAndStableRemoval, HrPaging, MissionReceipts, QuantumRecovery, SupplyScopeAndUncertainty, OfflineSimulationChecks, ServiceRolePreferences, OfflineNameSources, AmbienceCatalogFixtures, AmbienceSchedulingAndIsolation, VisibilityGatedSpeech, BoundedAudienceRegistration, DurableRegistrationAndRecovery, LargeBackgroundRegistration, RegistrationCancellationAndSourceFailure, OfflineFileWorker, IndexedHrSearchAndPaging, HrWhileImporting, DurablePersonnelPreferences, PreferenceJournalInterruptedFrame, ConcurrentRegistryCommandsAndRegistration, RegistryCoordinatorBurstAndDrain, RegistryCoordinatorScopeFailure, ChatIntakeMetadataAndVisibility, ChatExplicitCommandsAndPriorityEnlistment, AutomaticParticipationAndRestrictions, TwitchDeviceAuthorizationTransport, TwitchWireChatDispatch,
            TwitchAccountTests.Run, TwitchConnectionTests.Run, TwitchVaultTests.Run, TwitchServiceTests.Run, PersonnelMigrationTests.Run, IndependentDatabaseTests.CampaignIsolation,
            IndependentDatabaseTests.CareerReplay, OperationsDatabaseTests.Run, InterventionStorageTests.Run,
            ImportControlsTests.Run, OfflineImportPanelTests.ProcessingPanelLargeRosters,
            OfflineImportPanelTests.ProcessingPanelFileFailure, RosterBrowserTests.Run,
            RosterBrowserTests.LiveSnapshotDuringImport, ReadOnlyPersonnelTests.Run, TwitchConnectionPanelTests.Run,
            MissionAssignmentStoreTests.Run, MissionAssignmentServiceTests.Run, SaveRevisionStoreTests.Run,
            MissionSaveResumeTests.Run, NativeSaveCaptureTests.Run, MissionResultServiceTests.Run,
            RosterBrowserTests.CareerSelection, AmbiencePreviewPanelTests.Run, RaidIdentityMarkerTests.Run, NativeRaidEnvelopeTests.Run, NativeTerminalOutcomeTests.Run, TwitchSpeechBridgeTests.Run };
        int failed = 0;
        foreach (var test in cases)
        {
            var label = test.Method.Name == "Run" ? test.Method.DeclaringType.Name : test.Method.Name;
            try { test(); Console.WriteLine("PASS " + label); }
            catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL " + label + ": " + ex.Message); }
        }
        Console.WriteLine((cases.Length - failed) + "/" + cases.Length + " portable fixture groups passed.");
        return failed == 0 ? 0 : 1;
    }
}
