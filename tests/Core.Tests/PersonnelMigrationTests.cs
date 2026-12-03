using System;
using System.IO;
using System.Linq;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class PersonnelMigrationTests
{
    private const string Channel = "channel-A";
    private const string Profile = "profile-A";
    private const string First = "v000";
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole("crew", "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole("clone.a", "Clone A", ServiceBranch.Clone, true, true, true),
        new ServiceRole("clone.b", "Clone B", ServiceBranch.Clone, true, true, true)
    });

    private static PreferenceCommand Restrict(string viewer, string operation, PreferenceAction action) =>
        new PreferenceCommand(Channel, Profile, viewer, operation, 0, action);

    private static PersonnelEntry Person(string id, string alias = null) =>
        new PersonnelEntry(Channel, id, alias ?? id, true, tacticalAllowed: true);

    private static void Check(bool expected, string detail)
    {
        if (!expected) throw new InvalidDataException(detail);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidDataException("Expected " + typeof(T).Name);
    }

    internal static void Run()
    {
        string directory = Directory.CreateTempSubdirectory("dp-migration-").FullName;
        string source = Path.Combine(directory, "legacy.bin");
        string db = Path.Combine(directory, "personnel.sqlite3");
        var random = new Random(23);
        var retired = Restrict("unknown", "retire-unknown", PreferenceAction.RetireAll);
        var crewOnly = Restrict("crew-only", "restrict-crew", PreferenceAction.CrewOnly);
        PreferenceCommand paid;
        long originalRevision;
        try
        {
            using (var legacy = PersonnelJournal.Open(source,Channel,Profile))
            {
                for (int group=0; group<3; group++)
                {
                    var batch = Enumerable.Range(group*100,100).Select(i => Person("v"+i.ToString("D3"))).ToArray();
                    Check(legacy.ApplyBatch(batch, Roles, random).All(r => r==RegistrationOutcome.Created), "Seed roster");
                }
                string newRole = legacy.Find(First).ServiceRoleId=="clone.a" ? "clone.b" : "clone.a";
                paid = new PreferenceCommand(Channel,Profile,First,"paid",1,PreferenceAction.VerifiedTransfer,
                    newRole,"provider","one-receipt",7,7);
                Check(legacy.ApplyPreference(paid,Roles)==PreferenceOutcome.Applied &&
                    legacy.ApplyPreference(retired,Roles)==PreferenceOutcome.Applied &&
                    legacy.ApplyPreference(crewOnly,Roles)==PreferenceOutcome.Applied, "Seed receipt and restrictions");
                originalRevision = legacy.Revision;
            }
            using (var file = new FileStream(source,FileMode.Append,FileAccess.Write)) file.Write(new byte[3],0,3);
            byte[] original = File.ReadAllBytes(source);
            File.SetAttributes(source,File.GetAttributes(source)|FileAttributes.ReadOnly);

            using (var migrated = PersonnelJournal.OpenDatabase(db,Channel,Profile,source))
            {
                Check(migrated.Count==300 && migrated.Revision==originalRevision && migrated.RecoveredTailBytes==3 &&
                    migrated.Find("v299")!=null && migrated.FindPreference(First).Revision==2 &&
                    migrated.Find(First).ServiceRoleId==paid.RoleId, "Legacy roles, revisions, interrupted tail");
                Check(migrated.ApplyPreference(paid,Roles)==PreferenceOutcome.Duplicate &&
                    migrated.ApplyPreference(new PreferenceCommand(Channel,Profile,First,"second-operation",2,
                        PreferenceAction.VerifiedTransfer,"clone.a","provider","one-receipt",7,7),Roles)==PreferenceOutcome.Conflict,
                    "Paid receipts must retain operation and provider idempotence");
                Check(migrated.ApplyPreference(retired,Roles)==PreferenceOutcome.Duplicate &&
                    migrated.ParticipationFor("unknown")==ParticipationMode.Retired &&
                    migrated.ParticipationFor("crew-only")==ParticipationMode.CrewOnly, "ID-only restrictions after import");
                Expect<IOException>(() => { using (PersonnelJournal.OpenDatabase(db,Channel,Profile)) {} });
                using (var reader = new SqliteStore(db))
                    Check((long)reader.Scalar("SELECT COUNT(*) FROM dp_personnel")==300, "Concurrent reporting connection");
                var results = migrated.ApplyBatch(new[] {Person(First,"New alias"),Person("crew-only"),Person("unknown")}, Roles, random);
                Check(results.SequenceEqual(new[] { RegistrationOutcome.Updated,RegistrationOutcome.Created,RegistrationOutcome.Rejected }) &&
                    !migrated.Find("crew-only").TacticalAllowed && migrated.Find("crew-only").ServiceRoleId=="crew",
                    "Registration must preserve preferences and enforce imported restrictions");
                Check(migrated.ApplyPreference(Restrict(First,"retire-registered",PreferenceAction.RetireAll), Roles)==PreferenceOutcome.Applied,
                    "Persist changed registered preference");
            }

            Check(File.ReadAllBytes(source).SequenceEqual(original), "Migration mutated its source");
            using (var restarted = PersonnelJournal.OpenDatabase(db,Channel,Profile,source))
                Check(restarted.Count==301 && restarted.Revision==originalRevision+2 &&
                    restarted.FindPreference(First).Revision==3 && restarted.Find(First).Alias=="New alias" &&
                    restarted.ParticipationFor(First)==ParticipationMode.Retired &&
                    restarted.FindPreference("crew-only").Revision==2 && restarted.ApplyPreference(paid,Roles)==PreferenceOutcome.Duplicate,
                    "Reopen must retain SQLite updates without repeating import");

            string corrupt = Path.Combine(directory, "corrupt.bin");
            byte[] damaged = (byte[])original.Clone();
            damaged[damaged.Length-4] ^= 1;
            File.WriteAllBytes(corrupt,damaged);
            string retry = Path.Combine(directory, "retry.sqlite3");
            Expect<InvalidDataException>(() => { using (PersonnelJournal.OpenDatabase(retry,Channel,Profile,corrupt)) {} });
            Check(File.ReadAllBytes(corrupt).SequenceEqual(damaged), "Corruption handler touched source");
            using (var recovered = PersonnelJournal.OpenDatabase(retry,Channel,Profile,source))
                Check(recovered.Count==300 && recovered.Revision==originalRevision && recovered.ApplyPreference(paid,Roles)==PreferenceOutcome.Duplicate,
                    "Failed migration must roll back every imported row and allow correction");
            string wrong = Path.Combine(directory, "wrong.sqlite3");
            Expect<InvalidDataException>(() => { using (PersonnelJournal.OpenDatabase(wrong,"different",Profile,source)) {} });
            using (var corrected = PersonnelJournal.OpenDatabase(wrong,Channel,Profile,source))
                Check(corrected.Count==300, "Wrong-scope import must not bind an empty database");
            Expect<InvalidDataException>(() => { using (PersonnelJournal.OpenDatabase(db,"different",Profile)) {} });

            string late = Path.Combine(directory,"late.sqlite3");
            using (var empty = PersonnelJournal.OpenDatabase(late,Channel,Profile,Path.Combine(directory,"missing")))
                Check(empty.Count==0, "Missing old profile must permit first startup");
            using (var imported = PersonnelJournal.OpenDatabase(late,Channel,Profile,source))
                Check(imported.Count==300 && imported.ParticipationFor("unknown")==ParticipationMode.Retired,
                    "A later locator must restore legacy opt-outs into an unused database");
            string divergent = Path.Combine(directory,"divergent.sqlite3");
            using (var existing = PersonnelJournal.OpenDatabase(divergent,Channel,Profile))
                existing.ApplyPreference(Restrict("local-only","local-retire",PreferenceAction.RetireAll));
            Expect<InvalidDataException>(() => { using (PersonnelJournal.OpenDatabase(divergent,Channel,Profile,source)) {} });
            using (var existing = PersonnelJournal.OpenDatabase(divergent,Channel,Profile))
                Check(existing.Revision==1 && existing.Count==0 && existing.ParticipationFor("local-only")==ParticipationMode.Retired,
                    "Late conflicting histories must leave the SQLite registry intact");
            Check(File.ReadAllBytes(source).SequenceEqual(original), "Late conflicting import changed the legacy journal");
            Expect<ArgumentException>(() => { using (PersonnelJournal.OpenDatabase(db,Channel,Profile,db)) {} });
        }
        finally
        {
            if (File.Exists(source)) File.SetAttributes(source,FileAttributes.Normal);
            Directory.Delete(directory,true);
        }
    }
}
