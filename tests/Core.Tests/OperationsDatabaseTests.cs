using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class OperationsDatabaseTests
{
    private const string Channel = "channel-fixture", Profile = "profile-fixture", Role = "clone.portable";
    private static readonly PersonnelEntry Person = new PersonnelEntry(Channel, "private-viewer-canary",
        "Private Alias Canary", true, Role, tacticalAllowed: true);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole("crew", "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Clone", ServiceBranch.Clone, true, true, true)
    });

    private static void Check(bool value, string detail)
    {
        if (!value) throw new Exception(detail);
    }

    private static void MustRejectFile(Action open)
    {
        try { open(); }
        catch (InvalidDataException) { return; }
        throw new Exception("File scope, schema or conflicting receipt accepted");
    }

    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("dp-databases-").FullName;
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile);
        try
        {
            Operations(files);
            Analytics(files);
            MustRejectFile(() => { using (new OperationsDatabase(files.AnalyticsPath, Channel, Profile)) { } });
            MustRejectFile(() => { using (new AnalyticsDatabase(files.OperationsPath, Channel, Profile)) { } });
            MustRejectFile(() => { using (new OperationsDatabase(files.OperationsPath, "other", Profile)) { } });
            MustRejectFile(() => { using (new AnalyticsDatabase(files.AnalyticsPath, Channel, "other")) { } });
            using (var raw = new SqliteStore(files.OperationsPath)) raw.Execute("PRAGMA user_version=99");
            MustRejectFile(() => { using (files.OpenOperations()) { } });
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Operations(PersonnelDatabaseFiles files)
    {
        var first = new DeploymentKey("campaign-canary", "mission-canary");
        var second = new DeploymentKey("different-campaign", first.NativeMissionId);
        var result = new MissionResult(MissionOutcome.Extracted, 0, 72);
        string origin;
        using (var db = files.OpenOperations())
        {
            origin = db.DatabaseId;
            Check(db.RecordResult(first, result, "shift") == MutationResult.Rejected, "Result without an operative");
            Check(db.RecordAssignment(first, Person, Roles, Role) == MutationResult.Applied, "Assignment");
            Check(db.RecordAssignment(first, Person, Roles, "other") == MutationResult.Conflict, "Conflicting assignment");
            Check(db.RecordAssignment(first, Person, Roles, Role) == MutationResult.Duplicate, "Repeated assignment");
            Check(db.RecordResult(first, result, "shift") == MutationResult.Applied, "First result");
            Check(db.RecordResult(first, result, "shift") == MutationResult.Duplicate, "Repeated result");
            Check(db.RecordResult(first, result, "other-shift") == MutationResult.Conflict, "Session reassignment");
            Check(db.RecordAssignment(second, Person, Roles, Role) == MutationResult.Applied, "Reused mission ID across campaigns");
            Check(db.RecordResult(second, new MissionResult(MissionOutcome.Died, null, null), "shift") == MutationResult.Applied,
                "Result with missing native fields");
            var stream = db.ReadChanges(0, 10);
            Check(stream.Count == 4 && stream[0].Deployment.Result == null && stream[0].Deployment.SessionId == null &&
                stream[1].Deployment.SessionId == "shift" && db.HasChange(stream[1].Sequence, stream[1].EventId) &&
                !db.HasChange(stream[0].Sequence, stream[1].EventId), "Immutable paged receipts");

            Check(db.RecordIssue(first, "lot", "stock-instance", 100) == MutationResult.Applied, "Verified issue");
            Check(db.RecordIssue(first, "lot", "stock-instance", 100) == MutationResult.Duplicate, "Duplicate issue");
            Check(db.RecordIssue(first, "lot", "wrong-stock", 100) == MutationResult.Conflict, "Conflicting provenance");
            Check(db.RecordMove(second, "lot", "use", SupplyBucket.QuantumLinked, SupplyBucket.ExpendedOrLost, 30)
                == MutationResult.Rejected, "Cross-save movement");
            Check(db.RecordMove(first, "lot", "use", SupplyBucket.QuantumLinked, SupplyBucket.ExpendedOrLost, 30)
                == MutationResult.Applied, "Verified consumption");
        }

        using (var a = files.OpenOperations())
        using (var b = files.OpenOperations())
        {
            Check(a.DatabaseId == origin && a.FindDeployment(first).Result.ConfirmedKills == 0, "Reopened mission");
            Check(a.RecordMove(first, "lot", "use", SupplyBucket.QuantumLinked, SupplyBucket.ExpendedOrLost, 30)
                == MutationResult.Duplicate, "Restart replay");
            Check(a.RecordMove(first, "lot", "use", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 30)
                == MutationResult.Conflict, "Receipt reused with changed meaning");
            var compete = new[] { Task.Run(() => a.RecordMove(first, "lot", "recall-a",
                SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 70)), Task.Run(() => b.RecordMove(first,
                "lot", "recall-b", SupplyBucket.QuantumLinked, SupplyBucket.Reclaimed, 70)) };
            Task.WaitAll(compete);
            Check(compete.Count(t => t.Result == MutationResult.Applied) == 1 &&
                compete.Count(t => t.Result == MutationResult.Rejected) == 1, "Concurrent double return");
            var lot = a.FindLot(first, "lot");
            Check(lot.Issued == 100 && lot.Quantity(SupplyBucket.Reclaimed) == 70 &&
                lot.Quantity(SupplyBucket.ExpendedOrLost) == 30 && lot.Quantity(SupplyBucket.QuantumLinked) == 0,
                "Supply conservation after reopen and competing recall");
            Check(a.RecordMove(first, "lot", "invalid", SupplyBucket.ExpendedOrLost, SupplyBucket.QuantumLinked, 1)
                == MutationResult.Rejected, "Terminal bucket moved back to stock");
        }
    }

    private static void Analytics(PersonnelDatabaseFiles files)
    {
        using (var source = files.OpenOperations())
        {
            using (var db = files.OpenAnalytics())
            {
                Check(db.Project(source, 1) == 1 && db.ReadSession("shift") == null, "Assignment counted as outcome");
                Check(db.Project(source, 1) == 1 && db.ReadSession("shift").Completed == 1, "Bounded analytic projection");
            }
            using (var db = files.OpenAnalytics())
            {
                Check(db.Project(source, 16) == 2 && db.Project(source, 16) == 0, "Cursor failed to survive restart");
                var shift = db.ReadSession("shift");
                Check(shift.Completed == 2 && shift.Extracted == 1 && shift.Casualties == 1 &&
                    shift.KnownKills == 0 && shift.MissionsWithKnownKills == 1 &&
                    shift.LongestKnownTurns == 72 && shift.MissionsWithKnownTurns == 1, "Unknown metrics counted as zero");
                var offline = new DeploymentKey("offline-save", "mission-without-session");
                Check(source.RecordAssignment(offline, Person, Roles, Role) == MutationResult.Applied &&
                    source.RecordResult(offline, new MissionResult(MissionOutcome.Extracted, 5, 10)) == MutationResult.Applied &&
                    source.FindDeployment(offline).SessionId == null && source.FindDeployment(offline).Result.ConfirmedKills == 5 &&
                    db.Project(source) == 2 && db.ReadSession("shift").Completed == 2, "Offline career required a stream session");
                // A separately reconstructed operations file may repeat the logical mission.
                using (var replica = new OperationsDatabase(":memory:", Channel, Profile))
                {
                    var key = new DeploymentKey("campaign-canary", "mission-canary");
                    replica.RecordAssignment(key, Person, Roles, Role);
                    replica.RecordResult(key, new MissionResult(MissionOutcome.Extracted, 0, 72), "shift");
                    Check(db.Project(replica, 10) == 2 && db.ReadSession("shift").Completed == 2, "Rebuilt source double counted");
                }
                using (var conflict = new OperationsDatabase(":memory:", Channel, Profile))
                {
                    var unique = new DeploymentKey("new-save", "new-mission");
                    conflict.RecordAssignment(unique, Person, Roles, Role);
                    conflict.RecordResult(unique, new MissionResult(MissionOutcome.Other, null, null), "new-shift");
                    var key = new DeploymentKey("campaign-canary", "mission-canary");
                    conflict.RecordAssignment(key, Person, Roles, Role);
                    conflict.RecordResult(key, new MissionResult(MissionOutcome.Other, null, null), "shift");
                    MustRejectFile(() => db.Project(conflict, 10));
                    Check(db.ReadSession("new-shift") == null && db.ReadSession("shift").Completed == 2,
                        "Conflict did not roll back the entire projection page");
                    Check(db.Project(conflict, 2) == 2 && db.ReadSession("new-shift").KnownKills == null &&
                        db.ReadSession("new-shift").LongestKnownTurns == null, "Rolled back cursor advanced, or missing fields filled");
                }
            }
        }

        string contents = Encoding.UTF8.GetString(File.ReadAllBytes(files.AnalyticsPath));
        foreach (string value in new[] { Person.ViewerId, Person.Alias, "campaign-canary", "mission-canary", "stock-instance" })
            Check(!contents.Contains(value, StringComparison.Ordinal), "Private identifier leaked into analytics");
    }
}
