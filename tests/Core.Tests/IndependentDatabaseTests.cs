using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class IndependentDatabaseTests
{
    private const string Channel = "test-channel";
    private const string Profile = "local-profile";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[] {
        new ServiceRole("crew", "Crewman", ServiceBranch.Crew, true, true, false),
        new ServiceRole("clone.test", "Test clone", ServiceBranch.Clone, true, true, true)
    });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void CampaignIsolation()
    {
        var root = Directory.CreateTempSubdirectory("dp-isolation-").FullName;
        try
        {
            var applicationData = Path.Combine(root, "AppData");
            var saves = Directory.CreateDirectory(Path.Combine(root, "Quasimorph", "Saves")).FullName;
            var campaign = Path.Combine(saves, "campaign-a");
            File.WriteAllText(campaign, "native snapshot A");

            var files = PersonnelDatabaseFiles.InApplicationData(applicationData, Channel, Profile);
            var different = PersonnelDatabaseFiles.InApplicationData(applicationData, Channel, "another profile");
            var foreign = PersonnelDatabaseFiles.InApplicationData(applicationData, "another channel", Profile);
            Check(files.DirectoryPath != different.DirectoryPath && files.DirectoryPath != foreign.DirectoryPath,
                "Channels and mod profiles must have distinct locations.");
            var defaults = PersonnelDatabaseFiles.ForProfile(Channel, Profile);
            Check(defaults.DirectoryPath.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "DisposablePersonnel", "databases") + Path.DirectorySeparatorChar,
                StringComparison.Ordinal), "Production path must use local application data.");
            Check(!Directory.Exists(files.DirectoryPath), "Resolving files performed caller-thread disk I/O.");

            var names = Path.Combine(root, "names.txt");
            File.WriteAllLines(names, Enumerable.Range(0, 2500).Select(i => "Test crew " + i));
            using var reading = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var import = PersonnelImportJob.StartForProfile(files, Roles, () => {
                reading.Set();
                if (!resume.Wait(Deadline)) throw new TimeoutException();
                return OfflineNameFile.Read(names, Channel, true).Entries;
            }, 2500, batchSize: 32, deterministicSeed: 1);
            try
            {
                Check(reading.Wait(Deadline) && !import.Completion.IsCompleted && import.Status.HandledRows == 0,
                    "Waiting on the offline source blocked caller progress.");
            }
            finally { resume.Set(); }
            var done = import.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(done.Phase == ImportPhase.Completed && done.HandledRows == 2500 && done.PeakPending <= 32 &&
                done.Fraction == 1 && import.ReadIndex.Count == 2500, "Large roster did not finish within the batch limit.");

            string id = OfflineNames.Parse(Channel, "Test crew 100", true).Entries.Single().ViewerId;
            var imported = import.ReadIndex.Find(id);
            byte[] bytesBefore = File.ReadAllBytes(files.PersonnelPath);
            Check(Encoding.ASCII.GetString(bytesBefore, 0, 16) == "SQLite format 3\0", "Roster is not a SQLite database.");
            File.WriteAllText(campaign, "old native snapshot");
            File.Delete(campaign);
            File.WriteAllText(Path.Combine(saves, "campaign-b"), "native snapshot B");
            Check(File.ReadAllBytes(files.PersonnelPath).SequenceEqual(bytesBefore), "Switching campaigns modified the roster.");

            var worker = RegistryCoordinator.StartForProfile(files, Roles);
            try
            {
                Check(worker.Ready.WaitAsync(Deadline).GetAwaiter().GetResult() == RegistryWorkerPhase.Running &&
                    worker.ReadIndex.Count == 2500 && worker.ReadIndex.Find(id).ServiceRoleId == imported.ServiceRoleId,
                    "The continuous worker could not see the imported viewer after changing saves.");
                Check(worker.TryEnlist("joined-in-second-save", new PersonnelEntry(Channel, "joined-live", "Live alias", true),
                    out var ticket) == CommandAdmission.Queued, "Live enrollment rejected.");
                Check(SpinWait.SpinUntil(() => ticket.Result.Terminal, Deadline) &&
                    ticket.Result.EnrollmentOutcome == RegistrationOutcome.Created, "Live enrollment was not persisted.");
                using var careers = files.OpenCareers();
                Check(careers.GetCareer(id).Assigned == 0, "Career reader could not coexist with the registry.");
            }
            finally { worker.RequestStop(); worker.Completion.WaitAsync(Deadline).GetAwaiter().GetResult(); }

            Directory.Delete(Path.GetDirectoryName(saves), true);
            using var reopened = files.OpenPersonnel();
            using var other = foreign.OpenPersonnel();
            Check(reopened.Count == 2501 && reopened.Find("joined-live").Alias == "Live alias" && other.Count == 0,
                "Save deletion or channel switch lost or leaked viewer data.");
            Check(!File.Exists(files.OperationsPath) && !File.Exists(files.AnalyticsPath),
                "Registering viewers created unrelated stores.");
        }
        finally { Directory.Delete(root, true); }
    }

    public static void CareerReplay()
    {
        var root = Directory.CreateTempSubdirectory("dp-career-").FullName;
        try
        {
            var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile);
            var person = new PersonnelEntry(Channel, "operative", "Personnel alias only", true, "clone.test",
                PersonnelSource.Twitch, true);
            var first = new DeploymentKey("campaign-a","mission-1");
            var second = new DeploymentKey("campaign-b","mission-1");
            var result = new MissionResult(MissionOutcome.Extracted, null, 13);
            var secondResult = new MissionResult(MissionOutcome.Died, 0, null);
            var backup = Path.Combine(root, "operations-backup");
            using (var ops = files.OpenOperations())
            {
                Check(ops.RecordAssignment(first, person, Roles, "clone.test") == MutationResult.Applied, "First assignment");
            }
            File.Copy(files.OperationsPath, backup);
            using (var ops = files.OpenOperations())
            using (var careers = files.OpenCareers())
            {
                ops.RecordResult(first, result, "stream1");
                ops.RecordAssignment(second, person, Roles, "clone.test");
                ops.RecordResult(second, secondResult, "stream2");
                Check(careers.Project(ops, 1) == 1 && careers.GetCareer("operative").Finalized == 0,
                    "First committed page must contain only the assignment.");
            }
            using (var ops = files.OpenOperations())
            using (var careers = files.OpenCareers())
            {
                Check(careers.Project(ops, 8) == 3 && careers.Project(ops, 1) == 0, "Resume at the committed receipt.");
                var totals = careers.GetCareer("operative");
                Check(totals.Assigned == 2 && totals.Finalized == 2 && totals.Extracted == 1 && totals.Casualties == 1 &&
                    totals.KnownKills == 0 && totals.DeploymentsWithKnownKills == 1 && totals.LongestKnownTurns == 13,
                    "Campaigns, unknown kills, measured zero or turns combined incorrectly.");
            }
            File.Copy(backup, files.OperationsPath, true);
            using (var ops = files.OpenOperations())
            using (var careers = files.OpenCareers())
            {
                ops.RecordResult(first, result, "stream1");
                var third = new DeploymentKey("campaign-c", "mission-1");
                ops.RecordAssignment(third, person, Roles, "clone.test");
                ops.RecordResult(third, new MissionResult(MissionOutcome.Abandoned, 2, 4), "stream3");
                Check(careers.Project(ops, 8) == 4, "Restored operations file must restart the changed history.");
                var totals = careers.GetCareer("operative");
                Check(totals.Assigned == 3 && totals.Finalized == 3 && totals.Casualties == 1 &&
                    totals.Abandoned == 1 && totals.KnownKills == 2, "Restored operations erased or duplicated career credit.");
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
