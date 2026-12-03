using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class MissionResultServiceTests
{
    private const string Channel = "fixture-channel", Role = "clone.scout";
    private const string Viewer = "first-viewer", OtherViewer = "other-viewer";
    private const int HistoricalAssignments = 65;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Scout clone", ServiceBranch.Clone, true, true, true)
    });

    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("dp-mission-results-").FullName;
        try { Exercise(root).GetAwaiter().GetResult(); }
        finally { Directory.Delete(root, true); }
    }

    private static async Task Exercise(string root)
    {
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, "profile");
        var service = new MissionResultService(files);
        var first = new DeploymentKey("first-lineage", "native-raid");
        var second = new DeploymentKey("second-lineage", first.NativeMissionId);
        var third = new DeploymentKey(first.SaveLineageId, "next-raid");
        var unknown = new DeploymentKey("other-lineage", first.NativeMissionId);
        var extraction = new MissionResult(MissionOutcome.Extracted, 0, 21);
        var death = new MissionResult(MissionOutcome.Died, null, null);
        var abandonment = new MissionResult(MissionOutcome.Abandoned, null, 13);

        Check(await Record(service, first, extraction) == MutationResult.Rejected &&
            (await service.ReadCareerAsync(Viewer).WaitAsync(Deadline)).Assigned == 0 &&
            !File.Exists(files.OperationsPath) && !File.Exists(files.PersonnelPath),
            "An empty profile accepted or created storage for an unknown assignment.");

        using (var operations = files.OpenOperations())
        using (var careers = files.OpenCareers())
        {
            Assign(operations, first, Viewer);
            Assign(operations, second, OtherViewer);
            Assign(operations, third, Viewer);
            for (int i = 0; i < HistoricalAssignments; i++)
                Assign(operations, new DeploymentKey(second.SaveLineageId, "historical-" + i), OtherViewer);
            Check(careers.Project(operations, 1) == 1 && careers.GetCareer(Viewer).Assigned == 1,
                "The fixture did not establish a partially synchronized HR cursor.");
        }
        foreach (var progress in new[] { MissionProgressKind.Unverified, MissionProgressKind.FloorTransition, MissionProgressKind.Resume })
            Check(await service.RecordAsync(progress, first, extraction).WaitAsync(Deadline) == MutationResult.Rejected,
                "An unverified observation, floor transition or resume accepted a terminal-looking result.");
        Check(await Record(service, unknown, extraction) == MutationResult.Rejected &&
            await Record(service, null, extraction) == MutationResult.Rejected &&
            await Record(service, first, null) == MutationResult.Rejected,
            "An unknown lineage, unverified identifier or missing outcome accepted a receipt.");
        using (var operations = files.OpenOperations())
            Check(operations.FindDeployment(first).Result == null && operations.FindDeployment(unknown) == null,
                "An unsupported observation finalized a raid or invented an assignment.");

        using (var destination = new SqliteStore(files.PersonnelPath))
            destination.Execute(@"CREATE TRIGGER fixture_stop_career BEFORE UPDATE OF outcome ON dp_career_missions
                BEGIN SELECT RAISE(ABORT, 'fixture projection interruption'); END");

        var results = await Task.WhenAll(Record(service, first, extraction, "broadcast"),
            Record(service, first, extraction, "broadcast"));
        Check(results.Count(result => result == MutationResult.Applied) == 1 &&
            results.Count(result => result == MutationResult.Duplicate) == 1,
            "Concurrent terminal callbacks did not produce exactly one durable receipt.");
        Check(await Record(service, second, death) == MutationResult.Applied &&
            await Record(service, third, abandonment) == MutationResult.Applied,
            "Death or abandonment was rejected for an independently assigned raid.");

        service = new MissionResultService(files);
        Check(await Record(service, first, extraction, "broadcast") == MutationResult.Duplicate &&
            await Record(service, first, death, "broadcast") == MutationResult.Conflict &&
            await Record(service, first, extraction, "wrong-broadcast") == MutationResult.Conflict,
            "A restart changed replay or conflict handling for the original outcome.");
        await ExpectProjectionFailure(service.ReadCareerAsync(Viewer));
        using (var careers = files.OpenCareers())
            Check(careers.GetCareer(Viewer).Finalized == 0, "The interrupted HR projection committed a partial result.");
        using (var operations = files.OpenOperations())
        {
            var original = operations.FindDeployment(first);
            var changes = operations.ReadChanges(0, OperationsDatabase.MaximumPageSize);
            Check(original.ViewerId == Viewer && original.Result.Outcome == MissionOutcome.Extracted &&
                original.Result.ConfirmedKills == 0 && original.Result.SurvivalTurns == 21 && original.SessionId == "broadcast" &&
                changes.Count(change => change.Kind == OperationChangeKind.Finalized) == 3,
                "Projection failure or a conflicting retry altered the durable terminal evidence.");
        }
        using (var destination = new SqliteStore(files.PersonnelPath)) destination.Execute("DROP TRIGGER fixture_stop_career");

        service = new MissionResultService(files);
        var firstCareer = await service.ReadCareerAsync(Viewer).WaitAsync(Deadline);
        var secondCareer = await service.ReadCareerAsync(OtherViewer).WaitAsync(Deadline);
        Check(firstCareer.Assigned == 2 && firstCareer.Finalized == 2 && firstCareer.Extracted == 1 &&
            firstCareer.Abandoned == 1 && firstCareer.Casualties == 0 && firstCareer.KnownKills == 0 &&
            firstCareer.DeploymentsWithKnownKills == 1 && firstCareer.LongestKnownTurns == 21,
            "The resumed HR projection did not preserve the exact viewer, results or known-zero metrics.");
        Check(secondCareer.Assigned == HistoricalAssignments + 1 && secondCareer.Finalized == 1 &&
            secondCareer.Casualties == 1 && secondCareer.Extracted == 0 && secondCareer.Abandoned == 0 &&
            secondCareer.DeploymentsWithKnownKills == 0 && secondCareer.LongestKnownTurns == null,
            "HR mixed viewers or save lineages, lost a projection page, or counted missing metrics as observations.");
        using (var careers = files.OpenCareers())
            Check(careers.GetCareer(Viewer).Finalized == 2 && careers.GetCareer(OtherViewer).Finalized == 1,
                "The synchronized careers did not persist after closing and reopening SQLite.");
        Check((await new MissionResultService(files).ReadCareerAsync(Viewer).WaitAsync(Deadline)).Finalized == 2,
            "A new projection pass double-counted a committed result.");

        var isolated = PersonnelDatabaseFiles.InApplicationData(root, Channel, "other-profile");
        using (var operations = isolated.OpenOperations()) Assign(operations, first, OtherViewer);
        var otherProfile = new MissionResultService(isolated);
        Check(await Record(otherProfile, first, abandonment) == MutationResult.Applied &&
            (await otherProfile.ReadCareerAsync(Viewer).WaitAsync(Deadline)).Finalized == 0 &&
            (await otherProfile.ReadCareerAsync(OtherViewer).WaitAsync(Deadline)).Abandoned == 1 &&
            (await service.ReadCareerAsync(OtherViewer).WaitAsync(Deadline)).Abandoned == 0,
            "An identical mission key exchanged results between broadcaster profiles.");
    }

    private static Task<MutationResult> Record(MissionResultService service, DeploymentKey key, MissionResult result, string session = null)
        => service.RecordAsync(MissionProgressKind.VerifiedTerminal, key, result, session).WaitAsync(Deadline);

    private static void Assign(OperationsDatabase operations, DeploymentKey key, string viewer)
    {
        var person = new PersonnelEntry(Channel, viewer, "Fixture Alias", true, Role, tacticalAllowed: true);
        Check(operations.RecordAssignment(key, person, Roles, Role) == MutationResult.Applied,
            "The fixture could not establish a verified assignment before observing a result.");
    }

    private static async Task ExpectProjectionFailure(Task<CareerTotals> read)
    {
        try { await read.WaitAsync(Deadline); }
        catch (SqliteStoreException) { return; }
        throw new InvalidOperationException("The injected projection failure was not observed by the HR caller.");
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
