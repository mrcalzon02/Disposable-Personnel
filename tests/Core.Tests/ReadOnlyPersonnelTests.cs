using System;
using System.IO;
using System.Linq;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class ReadOnlyPersonnelTests
{
    private const string Channel = "offline-hr";
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[] {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false)
    });

    public static void Run()
    {
        Check(typeof(SqliteStore).GetConstructor(new[] { typeof(string) }) != null,
            "The original one-argument SQLite constructor must remain callable by previously built assemblies.");
        var root = Directory.CreateTempSubdirectory("dp-read-only-personnel-").FullName;
        try
        {
            FirstBrowseLeavesNoFiles(root);
            ReadCommittedWhileOwnerIsOpen(root);
            RejectForeignOrInvalidDatabase(root);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void FirstBrowseLeavesNoFiles(string root)
    {
        var applicationData = Path.Combine(root, "missing-appdata");
        var files = PersonnelDatabaseFiles.InApplicationData(applicationData, Channel, "first-use");
        var empty = PersonnelRosterReader.Read(files, Roles);
        Check(empty.ChannelId == Channel && empty.ProfileId == "first-use" && empty.Count == 0 &&
            empty.JournalRevision == 0 && !Directory.Exists(applicationData),
            "Browsing a new scope created storage or returned the wrong scope.");
    }

    private static void ReadCommittedWhileOwnerIsOpen(string root)
    {
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, "active-owner");
        using (var writer = files.OpenPersonnel())
        {
            var people = Enumerable.Range(0, 300)
                .Select(index => new PersonnelEntry(Channel, "crew-" + index, "Crew " + index, true, tacticalAllowed: true));
            foreach (var batch in people.Chunk(64)) writer.ApplyBatch(batch, Roles, new Random(23));
            writer.ApplyPreference(new PreferenceCommand(Channel, files.ProfileId, "crew-0", "crew-only-known", 0,
                PreferenceAction.CrewOnly), Roles);
            writer.ApplyPreference(new PreferenceCommand(Channel, files.ProfileId, "unknown", "retire-unknown", 0,
                PreferenceAction.RetireAll), Roles);

            var first = PersonnelRosterReader.Read(files, Roles);
            Check(first.JournalRevision == writer.Revision && first.Count == 300 && first.Find("crew-299") != null &&
                first.FindPreference("crew-0").Revision == 2 &&
                first.ParticipationFor("crew-0") == ParticipationMode.CrewOnly &&
                first.ParticipationFor("unknown") == ParticipationMode.Retired && first.Find("unknown") == null,
                "The read snapshot disagreed with committed roster pages or participation preferences.");

            writer.ApplyBatch(new[] { new PersonnelEntry(Channel, "crew-0", "Updated crew", true) }, Roles, new Random(23));
            var latest = PersonnelRosterReader.Read(files, Roles);
            Check(first.Find("crew-0").Alias == "Crew 0" && latest.Find("crew-0").Alias == "Updated crew" &&
                first.JournalRevision + 1 == latest.JournalRevision && latest.FindPreference("crew-0").Revision == 2,
                "A later commit changed the prior snapshot or failed to refresh the roster.");

            using var transaction = new SqliteStore(files.PersonnelPath);
            transaction.Transaction(() =>
            {
                transaction.Execute("UPDATE dp_registry SET revision = revision + 1");
                transaction.Execute("UPDATE dp_personnel SET alias = ? WHERE viewer_id = ?", "Next commit", "crew-0");
                var beforeCommit = PersonnelRosterReader.Read(files, Roles);
                Check(beforeCommit.JournalRevision == latest.JournalRevision && beforeCommit.Find("crew-0").Alias == "Updated crew",
                    "A concurrent read took ownership or saw uncommitted edits.");
            });
        }

        var ownerPath = files.PersonnelPath + ".owner";
        File.Delete(ownerPath);
        byte[] before = File.ReadAllBytes(files.PersonnelPath);
        var attributes = File.GetAttributes(files.PersonnelPath);
        File.SetAttributes(files.PersonnelPath, attributes | FileAttributes.ReadOnly);
        try
        {
            var index = PersonnelRosterReader.Read(files, Roles);
            Check(index.Find("crew-0").Alias == "Next commit" && !File.Exists(ownerPath) &&
                File.ReadAllBytes(files.PersonnelPath).SequenceEqual(before),
                "Reading the read-only file created a writer lock or modified the committed database.");
        }
        finally { File.SetAttributes(files.PersonnelPath, attributes); }
    }

    private static void RejectForeignOrInvalidDatabase(string root)
    {
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, "validation");
        var other = PersonnelDatabaseFiles.InApplicationData(root, "another-channel", files.ProfileId);
        using (other.OpenPersonnel()) { }
        Directory.CreateDirectory(files.DirectoryPath);
        File.Copy(other.PersonnelPath, files.PersonnelPath);
        Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
        File.Delete(files.PersonnelPath);

        using (files.OpenOperations()) { }
        File.Copy(files.OperationsPath, files.PersonnelPath);
        Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
        File.Delete(files.PersonnelPath);

        File.WriteAllText(files.PersonnelPath, "damaged database");
        Expect<SqliteStoreException>(() => PersonnelRosterReader.Read(files, Roles));
        Check(!File.Exists(files.PersonnelPath + ".owner"), "Validation acquired a roster owner lock.");
        File.Delete(files.PersonnelPath);

        using (var writer = files.OpenPersonnel())
            writer.ApplyBatch(new[] { new PersonnelEntry(Channel, "viewer", "Valid record", true) }, Roles, new Random(23));
        using (var schema = new SqliteStore(files.PersonnelPath))
        {
            schema.Execute("UPDATE dp_database SET version = 9");
            Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
            schema.Execute("UPDATE dp_database SET version = 1");
            schema.Execute("UPDATE dp_registry SET schema_version = 9");
            Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
            schema.Execute("UPDATE dp_registry SET schema_version = 1");
            schema.Execute("UPDATE dp_personnel SET alias = ?", "<invalid>");
            Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
            Check((string)schema.Scalar("SELECT alias FROM dp_personnel") == "<invalid>",
                "The read path repaired or overwrote an invalid row.");
            schema.Execute("UPDATE dp_personnel SET viewer_id = ?, alias = ?", "", "Valid record");
            Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
            schema.Execute("UPDATE dp_personnel SET viewer_id = ?", "viewer");
            schema.Execute("DROP TABLE dp_preference_receipts");
            Expect<InvalidDataException>(() => PersonnelRosterReader.Read(files, Roles));
        }
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
