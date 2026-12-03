using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class MissionAssignmentStoreTests
{
    private const string Channel = "fixture-channel", Profile = "fixture-profile";
    private const string Role = "clone.a", OtherRole = "clone.b";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[] {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Clone A", ServiceBranch.Clone, true, true, true),
        new ServiceRole(OtherRole, "Clone B", ServiceBranch.Clone, true, true, true),
        new ServiceRole("support.bot", "Bot", ServiceBranch.Bot, true, true, true),
        new ServiceRole("clone.disabled", "Disabled clone", ServiceBranch.Clone, false, true, true),
        new ServiceRole("clone.deck-only", "Deck-only clone", ServiceBranch.Clone, true, true, false)
    });

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("dp-mission-assignment-").FullName;
        try
        {
            FirstAliasAndLifecycle(Path.Combine(root, "assignment.sqlite3"));
            ConcurrentAssignment(Path.Combine(root, "race.sqlite3"));
            PreserveVersionOne(Path.Combine(root, "version-one.sqlite3"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static PersonnelEntry Viewer(string id = "viewer", string alias = "Original alias", string channel = Channel,
        string role = Role, bool eligible = true, bool tactical = true)
        => new PersonnelEntry(channel, id, alias, eligible, role, tacticalAllowed: tactical);

    private static PersonnelEntry UnexpectedSelection() => throw new Exception("An existing mission invoked the fresh selector.");

    private static OperationsDatabase Open(string path) => new OperationsDatabase(path, Channel, Profile);

    private static void FirstAliasAndLifecycle(string path)
    {
        var key = new DeploymentKey("lineage-a", "native-mission");
        var noPick = new DeploymentKey("lineage-b", key.NativeMissionId);
        const string firstAlias = "Original \U0001F680 alias";
        using (var db = Open(path))
        {
            Check(db.ResolveAssignment(key, Role, Roles) == null && db.FindDeployment(key) == null,
                "A missing resume allocated an assignment.");
            Check(db.ResolveAssignment(key, Role, null, UnexpectedSelection) == null,
                "Missing role capability ran a fresh selector.");
            foreach (var invalidRole in new[] { ServiceRole.CrewId, "support.bot", "clone.disabled", "clone.deck-only", "unknown" })
                Check(db.ResolveAssignment(key, invalidRole, Roles, UnexpectedSelection) == null,
                    "Unsupported role capability ran a fresh selector.");
            var fresh = db.ResolveAssignment(key, Role, Roles, () => Viewer(alias: firstAlias));
            Check(fresh.Key.Equals(key) && fresh.ViewerId == "viewer" && fresh.DisplayAlias == firstAlias,
                "Fresh assignment did not freeze the viewer and alias.");
            Check(db.ResolveAssignment(noPick, Role, Roles, () => null) == null && db.FindDeployment(noPick) == null,
                "An empty candidate pool created a viewer record.");
            Check(db.ReadChanges(0, 100).Count == 1, "An empty candidate pool emitted an accounting event.");
        }

        using (var db = Open(path))
        {
            Check(db.ResolveAssignment(key, Role, Roles).DisplayAlias == firstAlias &&
                db.ResolveAssignment(key, Role, Roles, UnexpectedSelection).DisplayAlias == firstAlias &&
                db.ResolveAssignment(key, OtherRole, Roles, UnexpectedSelection) == null,
                "Reload or a duplicate launch changed the frozen name or used the wrong role.");
            Check(db.ResolveAssignment(noPick, Role, Roles, UnexpectedSelection) == null &&
                db.RecordAssignment(noPick, Viewer(alias: "Later eligibility"), Roles, Role) == MutationResult.Rejected,
                "A restarted fresh notification or legacy entry point reassigned a base-name mission.");

            var newMission = new DeploymentKey(key.SaveLineageId, "next-mission");
            Check(db.ResolveAssignment(newMission, Role, Roles, () => Viewer(alias: "Renamed viewer")).DisplayAlias == "Renamed viewer",
                "The current alias did not reach a genuinely new mission.");
            Check(db.FindDeployment(key).DisplayAlias == firstAlias, "A new mission changed the old alias.");

            var bad = new[] {
                Viewer(channel: "another-channel"), Viewer(role: OtherRole), Viewer(eligible: false), Viewer(tactical: false),
                Viewer(alias: "<b>Markup</b>"), Viewer(alias: "Hidden\u202Eformat"), Viewer(alias: "Multiline\u2028alias"),
                Viewer(alias: "Hidden\U000E0020tag"), Viewer(alias: new string('a', OfflineNames.MaximumAliasLength + 1))
            };
            for (int index = 0; index < bad.Length; index++)
            {
                var rejectedKey = new DeploymentKey(key.SaveLineageId, "rejected-" + index);
                Check(db.ResolveAssignment(rejectedKey, Role, Roles, () => bad[index]) == null &&
                    db.ResolveAssignment(rejectedKey, Role, Roles, UnexpectedSelection) == null &&
                    db.FindDeployment(rejectedKey) == null, "An unsafe or ineligible viewer was assigned or rerolled.");
            }

            Check(db.RecordResult(key, new MissionResult(MissionOutcome.Extracted, 0, 8), "stream-session") == MutationResult.Applied &&
                db.ResolveAssignment(key, Role, Roles) == null && db.ResolveAssignment(key, Role, Roles, UnexpectedSelection) == null,
                "A terminal deployment could be reactivated.");
            var changes = db.ReadChanges(0, 100);
            Check(changes.Count == 3 && changes.Count(change => change.Kind == OperationChangeKind.Assigned) == 2 &&
                changes[0].Deployment.DisplayAlias == firstAlias && changes[2].Deployment.DisplayAlias == firstAlias &&
                changes[2].Deployment.Result.Outcome == MissionOutcome.Extracted && db.FindDeployment(key).DisplayAlias == firstAlias,
                "Replaying selections changed mission history or emitted additional accounting events.");
        }
    }

    private static void ConcurrentAssignment(string path)
    {
        using var a = Open(path);
        using var b = Open(path);
        using var start = new Barrier(2);
        var key = new DeploymentKey("campaign", "race-mission");
        int choices = 0;
        Task<DeploymentRecord> Resolve(OperationsDatabase db, string alias) => Task.Run(() =>
        {
            if (!start.SignalAndWait(Timeout)) throw new TimeoutException();
            return db.ResolveAssignment(key, Role, Roles, () =>
            {
                Interlocked.Increment(ref choices);
                return Viewer(id: alias, alias: alias);
            });
        });

        var first = Resolve(a, "One");
        var second = Resolve(b, "Two");
        var results = Task.WhenAll(first, second).WaitAsync(Timeout).GetAwaiter().GetResult();
        Check(choices == 1 && results[0].ViewerId == results[1].ViewerId && results[0].DisplayAlias == results[1].DisplayAlias &&
            a.ReadChanges(0, 100).Count == 1, "Competing connections selected more than one viewer or emitted duplicate assignments.");
    }

    private static void PreserveVersionOne(string path)
    {
        var active = new DeploymentKey("lineage", "active-without-label");
        var complete = new DeploymentKey("lineage", "completed-without-label");
        string origin;
        using (var old = new SqliteStore(path))
        {
            origin = old.RequireKind("operations", Channel, Profile);
            old.Execute(@"CREATE TABLE deployment (lineage TEXT NOT NULL, mission TEXT NOT NULL, viewer TEXT NOT NULL, role TEXT NOT NULL,
                outcome INTEGER, kills INTEGER, turns INTEGER, session TEXT, PRIMARY KEY(lineage,mission))");
            old.Execute(@"CREATE TABLE deployment_change (sequence INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL UNIQUE,
                kind INTEGER NOT NULL, lineage TEXT NOT NULL, mission TEXT NOT NULL, UNIQUE(lineage,mission,kind),
                FOREIGN KEY(lineage,mission) REFERENCES deployment(lineage,mission))");
            old.Execute("INSERT INTO deployment(lineage,mission,viewer,role) VALUES(?,?,?,?)", active.SaveLineageId,
                active.NativeMissionId, "legacy-active", Role);
            old.Execute("INSERT INTO deployment VALUES(?,?,?,?,?,?,?,?)", complete.SaveLineageId, complete.NativeMissionId,
                "legacy-complete", Role, (int)MissionOutcome.Died, null, 21, "legacy-session");
            old.Execute("INSERT INTO deployment_change(event_id,kind,lineage,mission) VALUES(?,?,?,?)", "legacy-active-assigned", 1,
                active.SaveLineageId, active.NativeMissionId);
            old.Execute("INSERT INTO deployment_change(event_id,kind,lineage,mission) VALUES(?,?,?,?)", "legacy-assigned", 1,
                complete.SaveLineageId, complete.NativeMissionId);
            old.Execute("INSERT INTO deployment_change(event_id,kind,lineage,mission) VALUES(?,?,?,?)", "legacy-result", 2,
                complete.SaveLineageId, complete.NativeMissionId);
            old.Execute("PRAGMA user_version=1");
        }

        using var db = Open(path);
        var oldActive = db.FindDeployment(active);
        var oldResult = db.FindDeployment(complete);
        Check(db.DatabaseId == origin && oldActive.ViewerId == "legacy-active" && oldActive.DisplayAlias == null &&
            oldResult.ViewerId == "legacy-complete" && oldResult.DisplayAlias == null && oldResult.Result.Outcome == MissionOutcome.Died &&
            oldResult.Result.ConfirmedKills == null && oldResult.Result.SurvivalTurns == 21 && oldResult.SessionId == "legacy-session" &&
            db.HasChange(3, "legacy-result") && db.ReadChanges(0, 100).Count == 3,
            "Upgrading an operations database rewrote existing deployments, results, or receipts.");
        Check(db.ResolveAssignment(active, Role, Roles, UnexpectedSelection) == null &&
            db.ResolveAssignment(complete, Role, Roles, UnexpectedSelection) == null &&
            db.RecordAssignment(active, Viewer(id: "legacy-active"), Roles, Role) == MutationResult.Duplicate &&
            db.RecordResult(active, new MissionResult(MissionOutcome.Abandoned, null, null)) == MutationResult.Applied,
            "An alias-less legacy deployment rerolled or stopped supporting legacy result entry.");
        var newKey = new DeploymentKey("lineage", "new-mission");
        Check(db.ResolveAssignment(newKey, Role, Roles, () => Viewer()).DisplayAlias == "Original alias" &&
            db.ReadChanges(0, 100).Count == 5, "An upgraded store rejected new durable assignments.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
