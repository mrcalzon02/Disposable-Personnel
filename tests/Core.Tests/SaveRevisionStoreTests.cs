using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class SaveRevisionStoreTests
{
    private const string Channel = "save-revision-fixture", Profile = "profile-a", Role = "clone.fixture";
    private static readonly string First = new string('a', 64), Next = new string('b', 64);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Clone", ServiceBranch.Clone, true, true, true)
    });

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("dp-save-revision-").FullName;
        try
        {
            ExactMatchAndConflictingCopy(root);
            ConcurrentObservations(Path.Combine(root, "race.sqlite3"));
            MigrateVersionTwo(Path.Combine(root, "v2.sqlite3"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static OperationsDatabase Open(string path) => new OperationsDatabase(path, Channel, Profile);

    private static PersonnelEntry Viewer() => new PersonnelEntry(Channel, "viewer", "Original Alias", true, Role, tacticalAllowed: true);

    private static void ExactMatchAndConflictingCopy(string root)
    {
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile);
        var otherProfile = PersonnelDatabaseFiles.InApplicationData(root, Channel, "profile-b");
        var otherAccount = PersonnelDatabaseFiles.InApplicationData(root, "broadcaster-b", Profile);
        var key = new DeploymentKey("lineage-a", "mission-a");
        var copied = new DeploymentKey("another-lineage", key.NativeMissionId);
        var absent = new DeploymentKey(key.SaveLineageId, "no-assignment");
        string unknownFingerprint = new string('0', 64);
        using (var db = files.OpenOperations())
        {
            foreach (string invalid in new[] { null, "", new string('a', 63), First + "a", " " + First.Substring(1),
                new string('g', 64), "Ａ" + First.Substring(1) })
            {
                Check(db.RecordSaveRevision(invalid, key) == MutationResult.Rejected &&
                    db.LookupSaveRevision(invalid).Status == SaveRevisionStatus.Unknown &&
                    db.FindAssignmentForSaveRevision(invalid, Role) == null, "Invalid save digest was accepted.");
            }
            Check(db.RecordSaveRevision(First, null) == MutationResult.Rejected &&
                db.RecordSaveRevision(First, new DeploymentKey("bad\0lineage", "mission")) == MutationResult.Rejected,
                "Invalid mission identity was accepted.");
            Check(db.LookupSaveRevision(First).Status == SaveRevisionStatus.Unknown &&
                db.LookupSaveRevision(First).Key == null && db.FindAssignmentForSaveRevision(First, Role) == null &&
                db.ReadChanges(0, 100).Count == 0, "An unknown save load wrote or selected a mission decision.");
            using (var raw = new SqliteStore(files.OperationsPath, readOnly: true))
                Check((long)raw.Scalar("SELECT COUNT(*) FROM deployment_save_revision") == 0, "A lookup created a binding.");

            var assigned = db.ResolveAssignment(key, Role, Roles, Viewer);
            Check(assigned != null && db.RecordSaveRevision(First.ToUpperInvariant(), key) == MutationResult.Applied &&
                db.RecordSaveRevision(First, key) == MutationResult.Duplicate &&
                db.RecordSaveRevision(Next, key) == MutationResult.Applied, "Exact save observation was not idempotent.");
            var match = db.LookupSaveRevision(First);
            Check(match.Status == SaveRevisionStatus.Bound && key.Equals(match.Key) &&
                db.FindAssignmentForSaveRevision(First, Role).DisplayAlias == assigned.DisplayAlias &&
                db.FindAssignmentForSaveRevision(First, "clone.other") == null &&
                db.FindAssignmentForSaveRevision(unknownFingerprint, Role) == null,
                "Same bytes and role did not resolve the frozen assignment, or an unrelated load did.");
            Check(db.RecordSaveRevision(unknownFingerprint, absent) == MutationResult.Applied &&
                db.LookupSaveRevision(unknownFingerprint).Status == SaveRevisionStatus.Bound &&
                db.FindAssignmentForSaveRevision(unknownFingerprint, Role) == null && db.FindDeployment(absent) == null,
                "A verified save with no viewer selected on load.");
        }

        using (var db = files.OpenOperations())
        {
            Check(db.FindAssignmentForSaveRevision(First.ToUpperInvariant(), Role)?.Key.Equals(key) == true,
                "Reopen forgot the exact save revision.");
            Check(db.RecordSaveRevision(First, copied) == MutationResult.Conflict &&
                db.LookupSaveRevision(First).Status == SaveRevisionStatus.Ambiguous && db.LookupSaveRevision(First).Key == null &&
                db.FindAssignmentForSaveRevision(First, Role) == null, "Conflicting save copy still resolved a viewer.");
            Check(db.FindAssignmentForSaveRevision(Next, Role)?.Key.Equals(key) == true && db.ReadChanges(0, 100).Count == 1,
                "One ambiguous digest modified a sibling revision or the assignment history.");
        }

        using (var db = files.OpenOperations())
        {
            Check(db.RecordSaveRevision(First, key) == MutationResult.Conflict &&
                db.RecordSaveRevision(First.ToUpperInvariant(), copied) == MutationResult.Conflict &&
                db.LookupSaveRevision(First).Status == SaveRevisionStatus.Ambiguous,
                "Repeated original observations revived a previously ambiguous digest.");
            Check(db.RecordResult(key, new MissionResult(MissionOutcome.Abandoned, null, 5)) == MutationResult.Applied &&
                db.LookupSaveRevision(Next).Status == SaveRevisionStatus.Bound && db.FindAssignmentForSaveRevision(Next, Role) == null,
                "An exact save reactivated a terminal mission.");
        }

        foreach (var isolated in new[] { otherProfile, otherAccount })
        {
            using var db = isolated.OpenOperations();
            Check(db.LookupSaveRevision(First).Status == SaveRevisionStatus.Unknown &&
                db.RecordSaveRevision(First, copied) == MutationResult.Applied && db.LookupSaveRevision(First).Key.Equals(copied),
                "A sibling account or profile shared the original save revision or its ambiguity.");
        }
    }

    private static void ConcurrentObservations(string path)
    {
        using var a = Open(path);
        using var b = Open(path);
        var key = new DeploymentKey("lineage", "mission-a");
        var conflict = new DeploymentKey(key.SaveLineageId, "mission-b");

        MutationResult[] Race(string digest, DeploymentKey secondKey)
        {
            using var start = new Barrier(2);
            Task<MutationResult> Observe(OperationsDatabase db, string text, DeploymentKey observedKey) => Task.Run(() =>
            {
                if (!start.SignalAndWait(Deadline)) throw new TimeoutException();
                return db.RecordSaveRevision(text, observedKey);
            });
            return Task.WhenAll(Observe(a, digest, key), Observe(b, digest.ToUpperInvariant(), secondKey))
                .WaitAsync(Deadline).GetAwaiter().GetResult();
        }

        var same = Race(First, key);
        Check(same.Count(outcome => outcome == MutationResult.Applied) == 1 &&
            same.Count(outcome => outcome == MutationResult.Duplicate) == 1 && a.LookupSaveRevision(First).Key.Equals(key),
            "Concurrent duplicate observations were not serialized.");
        var different = Race(Next, conflict);
        Check(different.Count(outcome => outcome == MutationResult.Applied) == 1 &&
            different.Count(outcome => outcome == MutationResult.Conflict) == 1 &&
            a.LookupSaveRevision(Next).Status == SaveRevisionStatus.Ambiguous && a.LookupSaveRevision(Next).Key == null,
            "Concurrent conflicting observations escaped ambiguity quarantine.");
    }

    private static void MigrateVersionTwo(string path)
    {
        var key = new DeploymentKey("lineage", "active-v2");
        var complete = new DeploymentKey(key.SaveLineageId, "completed-v2");
        var blank = new DeploymentKey(key.SaveLineageId, "base-name-v2");
        string databaseId, eventId;
        using (var db = Open(path))
        {
            databaseId = db.DatabaseId;
            db.ResolveAssignment(key, Role, Roles, Viewer);
            db.ResolveAssignment(complete, Role, Roles, Viewer);
            db.ResolveAssignment(blank, Role, Roles, () => null);
            db.RecordResult(complete, new MissionResult(MissionOutcome.Extracted, 1, 9), "session");
            db.RecordIssue(complete, "lot", "provenance", 2);
            eventId = db.ReadChanges(0, 3)[2].EventId;
        }
        using (var raw = new SqliteStore(path))
        {
            raw.Execute("DROP TABLE deployment_save_revision");
            raw.Execute("PRAGMA user_version=2");
        }
        using (var upgraded = Open(path))
        {
            Check(upgraded.DatabaseId == databaseId && upgraded.HasChange(3, eventId) &&
                upgraded.FindDeployment(complete).Result.Outcome == MissionOutcome.Extracted &&
                upgraded.FindDeployment(complete).SessionId == "session" && upgraded.FindLot(complete, "lot").Issued == 2 &&
                upgraded.ResolveAssignment(blank, Role, Roles, Viewer) == null && upgraded.ReadChanges(0, 10).Count == 3,
                "Updating a v2 operations database altered results, supply, receipt identity or a base-name decision.");
            Check(upgraded.RecordSaveRevision(First, key) == MutationResult.Applied &&
                upgraded.FindAssignmentForSaveRevision(First, Role).DisplayAlias == "Original Alias",
                "An upgraded v2 database could not bind an active assignment to a verified save revision.");
        }
        using var after = new SqliteStore(path, readOnly: true);
        Check((long)after.Scalar("PRAGMA user_version") == 3, "Operations schema was not upgraded to v3.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
