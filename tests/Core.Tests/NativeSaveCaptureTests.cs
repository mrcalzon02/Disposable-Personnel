using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using static DisposablePersonnel.Persistence.CapturedSaveSection;

internal static class NativeSaveCaptureTests
{
    private const int Slot = 4;
    private const string HeaderText = "fixture header";
    private const string SessionText = "fixture session";
    private const string Channel = "fixture-channel", Role = "clone.assault", Viewer = "fixture-viewer";
    private const string OriginalAlias = "Frozen Capture Alias";
    // The UTF-16 surrogate pair crosses the 4096-character encoding boundary.
    private static readonly string DungeonText = new string('d', 4095) + "\U0001F680 fixture dungeon";
    private static readonly byte[] SessionBytes = Encoding.UTF8.GetBytes(SessionText);
    private static readonly byte[] DungeonBytes = Encoding.UTF8.GetBytes(DungeonText);
    private static readonly byte[] LegacyMetadata = Encoding.UTF8.GetBytes(HeaderText);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Assault clone", ServiceBranch.Clone, true, true, true)
    });

    internal static void Run()
    {
        var (saved, loaded, changed) = CanonicalCapture();
        RejectedCaptures();
        Budget();
        ResumeFromCapture(saved, loaded, changed).GetAwaiter().GetResult();
    }

    private static (SaveRevisionCandidate Saved, SaveRevisionCandidate Loaded, SaveRevisionCandidate Changed) CanonicalCapture()
    {
        var nativeSession = SessionBytes.ToArray();
        var nativeDungeon = DungeonBytes.ToArray();
        var saving = new SaveRevisionCapture(SaveCaptureMode.Save);
        saving.AddBinary(Dungeon, Slot, false, nativeDungeon);
        saving.AddText(Header, Slot, false, HeaderText);
        saving.AddBinary(Session, Slot, false, nativeSession);
        // Native buffers may already be reused by the time an attempt is sealed.
        nativeSession[0] ^= 1;
        nativeDungeon[0] ^= 1;
        var saved = Sealed(saving);

        var reading = new SaveRevisionCapture(SaveCaptureMode.Load);
        reading.AddText(Session, Slot + 1, true, SessionText);
        reading.AddText(Header, Slot + 1, true, HeaderText);
        reading.AddText(Dungeon, Slot + 1, true, DungeonText);
        var loaded = Sealed(reading);
        var expected = loaded.ComputeFingerprint();
        Check(saved.ComputeFingerprint() == expected,
            "Copying buffers, using text reads, or moving complete logical parts to another slot changed save identity.");
        nativeSession[1] ^= 1;
        nativeDungeon[1] ^= 1;
        Check(saved.ComputeFingerprint() == expected, "A subsequent buffer mutation changed the sealed revision.");

        var changedBytes = DungeonBytes.ToArray();
        changedBytes[0] ^= 1;
        var changed = Sealed(Complete(SaveCaptureMode.Load, state: changedBytes));
        var legacySaved = Sealed(Complete(SaveCaptureMode.Save, legacy: true));
        var legacyLoaded = Sealed(Complete(SaveCaptureMode.Load, legacy: true));
        var spaceLoaded = Sealed(Complete(SaveCaptureMode.Load, body: Space));
        Check(changed.ComputeFingerprint() != expected && legacySaved.ComputeFingerprint() != expected &&
            legacySaved.ComputeFingerprint() == legacyLoaded.ComputeFingerprint() && spaceLoaded.ComputeFingerprint() != expected,
            "Changed bytes, a distinct metadata format or a different state section collapsed to the same revision.");
        return (saved, loaded, changed);
    }

    private static void RejectedCaptures()
    {
        Rejects("a mixed save slot", c =>
        {
            c.AddBinary(Dungeon, Slot + 1, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("mixed manual and autosave groups", c =>
        {
            c.AddBinary(Dungeon, Slot, true, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("both modern header and legacy metadata", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Metadata, Slot, false, LegacyMetadata);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("both dungeon and space state", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddBinary(Space, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("a duplicate dungeon write", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("a binary header", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddBinary(Header, Slot, false, LegacyMetadata);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("text legacy metadata", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Metadata, Slot, false, HeaderText);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("an empty state buffer", c =>
        {
            c.AddBinary(Dungeon, Slot, false, Array.Empty<byte>());
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("an empty header", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, string.Empty);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("malformed UTF-16 in the header", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, "invalid\uD800");
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("a partial save missing session", c =>
        {
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
        });
        Rejects("a save with session written first", c =>
        {
            c.AddBinary(Session, Slot, false, SessionBytes);
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
        });
        Rejects("a load with session read last", c =>
        {
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddBinary(Session, Slot, false, SessionBytes);
        }, SaveCaptureMode.Load);
        Rejects("a save with the header written before state", c =>
        {
            c.AddText(Header, Slot, false, HeaderText);
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddBinary(Session, Slot, false, SessionBytes);
        });
        Rejects("a load with state read before the header", c =>
        {
            c.AddBinary(Session, Slot, false, SessionBytes);
            c.AddBinary(Dungeon, Slot, false, DungeonBytes);
            c.AddText(Header, Slot, false, HeaderText);
        }, SaveCaptureMode.Load);

        Check(Complete(SaveCaptureMode.Save, slot: -1).Seal(true) == null &&
            new SaveRevisionCapture(SaveCaptureMode.Load).Seal(true) == null,
            "A negative slot or empty attempt yielded a candidate.");
        var failed = Complete(SaveCaptureMode.Save);
        Check(failed.Seal(false) == null && failed.Seal(true) == null, "A failed native call could be sealed or retried.");
        var fallback = new SaveRevisionCapture(SaveCaptureMode.Load);
        fallback.AddBinary(Session, Slot, false, SessionBytes);
        fallback.Reject();
        fallback.AddBinary(Session, Slot + 1, true, SessionBytes);
        fallback.AddText(Header, Slot + 1, true, HeaderText);
        fallback.AddBinary(Dungeon, Slot + 1, true, DungeonBytes);
        Check(fallback.Seal(true) == null, "A rejected native fallback acquired a fingerprint despite otherwise coherent reads.");
    }

    private static void Budget()
    {
        int limit = SaveRevisionCapture.MaximumCaptureBytes;
        Check(limit == 8 * 1024 * 1024, "The native save capture memory budget changed.");
        // An ASCII code unit retained in memory reserves two bytes. The wider UTF-8 section reserves three.
        var state = new byte[limit - SessionBytes.Length - 2];
        Check(BudgetCapture("H", state, SessionBytes).Seal(true) != null,
            "A complete capture at the memory budget was rejected.");
        Check(BudgetCapture("界", state, SessionBytes).Seal(true) == null &&
            BudgetCapture("H", state, new byte[SessionBytes.Length + 1]).Seal(true) == null,
            "The capture ignored UTF-8 size or retained UTF-16 memory when reserving the budget.");
    }

    private static async Task ResumeFromCapture(SaveRevisionCandidate saved, SaveRevisionCandidate loaded, SaveRevisionCandidate changed)
    {
        string root = Directory.CreateTempSubdirectory("dp-capture-resume-").FullName;
        try
        {
            var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, "profile");
            using (var roster = files.OpenPersonnel())
            {
                var viewer = new PersonnelEntry(Channel, Viewer, OriginalAlias, true, tacticalAllowed: true);
                Check(roster.ApplyBatch(new[] { viewer }, Roles, new Random(1)).Single() == RegistrationOutcome.Created &&
                    roster.Find(Viewer)?.ServiceRoleId == Role, "The bridge fixture did not seed a tactical viewer.");
            }
            var key = new DeploymentKey("verified-lineage", "native-raid");
            var service = Reopen(files);
            var assigned = await service.ResolveAsync(key, Role, MissionEntryKind.Fresh).WaitAsync(Deadline);
            Check(assigned?.DisplayAlias == OriginalAlias, "The bridge fixture did not persist a frozen alias.");
            Check(await service.ResumeFromSaveRevisionAsync(loaded.ComputeFingerprint(), Role).WaitAsync(Deadline) == null,
                "A complete capture renewed a raid before the observed save was verified and bound.");
            Check(await service.RecordVerifiedSaveRevisionAsync(key, saved.ComputeFingerprint()).WaitAsync(Deadline) == MutationResult.Applied,
                "The verified sealed save could not bind the active raid.");
            using (var roster = files.OpenPersonnel())
            {
                var renamed = new PersonnelEntry(Channel, Viewer, "Updated Alias", true, tacticalAllowed: true);
                Check(roster.ApplyBatch(new[] { renamed }, Roles, new Random(1)).Single() == RegistrationOutcome.Updated,
                    "The bridge fixture did not commit the rename.");
            }

            service = Reopen(files);
            var resumed = await service.ResumeFromSaveRevisionAsync(loaded.ComputeFingerprint(), Role).WaitAsync(Deadline);
            Check(resumed != null && resumed.Key.Equals(key) && resumed.ViewerId == Viewer && resumed.DisplayAlias == OriginalAlias,
                "A coherent load failed to restore the frozen alias from the verified capture.");
            Check(await service.ResumeFromSaveRevisionAsync(changed.ComputeFingerprint(), Role).WaitAsync(Deadline) == null &&
                await service.ResumeFromSaveRevisionAsync(null, Role).WaitAsync(Deadline) == null,
                "A changed or unavailable capture selected an alias.");
            using var operations = files.OpenOperations();
            var changes = operations.ReadChanges(0, 8);
            Check(changes.Count == 1 && changes[0].Kind == OperationChangeKind.Assigned && changes[0].Deployment.Result == null,
                "The capture path created or finalized an extra raid receipt.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static SaveRevisionCapture Complete(SaveCaptureMode mode, bool legacy = false, CapturedSaveSection body = Dungeon,
        byte[] state = null, int slot = Slot)
    {
        var capture = new SaveRevisionCapture(mode);
        if (mode == SaveCaptureMode.Load) capture.AddBinary(Session, slot, false, SessionBytes);
        else capture.AddBinary(body, slot, false, state ?? DungeonBytes);
        if (legacy) capture.AddBinary(Metadata, slot, false, LegacyMetadata);
        else capture.AddText(Header, slot, false, HeaderText);
        if (mode == SaveCaptureMode.Save) capture.AddBinary(Session, slot, false, SessionBytes);
        else capture.AddBinary(body, slot, false, state ?? DungeonBytes);
        return capture;
    }

    private static SaveRevisionCapture BudgetCapture(string header, byte[] state, byte[] session)
    {
        var capture = new SaveRevisionCapture(SaveCaptureMode.Save);
        capture.AddBinary(Dungeon, Slot, false, state);
        capture.AddText(Header, Slot, false, header);
        capture.AddBinary(Session, Slot, false, session);
        return capture;
    }

    private static SaveRevisionCandidate Sealed(SaveRevisionCapture attempt)
    {
        var result = attempt.Seal(true);
        Check(result != null && attempt.Seal(true) == null, "A coherent capture did not yield exactly one sealed candidate.");
        return result;
    }

    private static void Rejects(string description, Action<SaveRevisionCapture> populate, SaveCaptureMode mode = SaveCaptureMode.Save)
    {
        var attempt = new SaveRevisionCapture(mode);
        populate(attempt);
        Check(attempt.Seal(true) == null, "The capture accepted " + description + ".");
    }

    private static MissionAssignmentService Reopen(PersonnelDatabaseFiles files)
    {
        var roster = PersonnelRosterReader.Read(files, Roles);
        return new MissionAssignmentService(files, Roles, PersonnelSource.Twitch, () => roster, _ => ParticipationMode.Automatic);
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
