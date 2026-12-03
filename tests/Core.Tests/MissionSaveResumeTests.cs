using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class MissionSaveResumeTests
{
    private const string Channel = "fixture-channel", Profile = "profile", Role = "clone.assault";
    private const string Format = "fixture-save-v1", Viewer = "viewer-a", Alias = "Original Alias";
    private const string OtherViewer = "viewer-b", OtherAlias = "Other Alias";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Assault clone", ServiceBranch.Clone, true, true, true)
    });

    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("dp-save-resume-").FullName;
        try
        {
            WireFormatVector();
            var revisions = Fingerprints(root);
            CancelFingerprintDuringRead();
            Exercise(root, revisions.First, revisions.Later, revisions.Other, revisions.Unbound).GetAwaiter().GetResult();
        }
        finally { Directory.Delete(root, true); }
    }

    private static void WireFormatVector()
    {
        using var floor = new MemoryStream(Encoding.ASCII.GetBytes("floor one\0"));
        using var global = new MemoryStream(Encoding.ASCII.GetBytes("session fixture\n"));
        var parts = new Dictionary<string, Stream> { ["mission-floor"] = floor, ["global"] = global };
        const string expected = "5c2eb238e043b5044492d65df436d99248270badef639a31311b33655a646ac0";
        Check(SaveRevisionFingerprint.Compute("quasimorph-fixture-v1", parts) == expected,
            "The save fingerprint wire format changed for fixed logical sections.");
    }

    private static (string First, string Later, string Other, string[] Unbound) Fingerprints(string root)
    {
        string metadata = Path.Combine(root, "writer-header");
        string firstState = Path.Combine(root, "writer-state");
        string laterState = Path.Combine(root, "later-state");
        string otherState = Path.Combine(root, "other-state");
        File.WriteAllText(metadata, "Synthetic raid metadata");
        File.WriteAllBytes(firstState, new byte[] { 0, 1, 2, 3, 255 });
        File.WriteAllBytes(laterState, new byte[] { 0, 1, 2, 4, 255 });
        File.WriteAllBytes(otherState, new byte[] { 5, 1, 2, 3, 255 });
        string copyRoot = Directory.CreateDirectory(Path.Combine(root, "copied")).FullName;
        string copyMetadata = Path.Combine(copyRoot, "other-header-name");
        string copyState = Path.Combine(copyRoot, "other-state-name");
        File.Copy(metadata, copyMetadata);
        File.Copy(firstState, copyState);

        var first = Digest(Format, ("metadata", metadata), ("state", firstState));
        var copied = Digest(Format, ("state", copyState), ("metadata", copyMetadata));
        var later = Digest(Format, ("metadata", metadata), ("state", laterState));
        var other = Digest(Format, ("metadata", metadata), ("state", otherState));
        var missing = Digest(Format, ("metadata", metadata));
        var relabeled = Digest(Format, ("Metadata", metadata), ("state", firstState));
        var changedFormat = Digest("fixture-save-v2", ("metadata", metadata), ("state", firstState));
        Check(first != null && first.Length == 64 && first.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            first == copied, "Copying, renaming or reordering complete logical parts changed the canonical digest.");
        Check(new[] { first, later, other, missing, relabeled, changedFormat }.Distinct(StringComparer.Ordinal).Count() == 6,
            "A byte change, missing part, logical section rename or format change reused a digest.");
        return (first, later, other, new[] { missing, relabeled, changedFormat });
    }

    private static string Digest(string format, params (string Label, string Path)[] parts)
    {
        var sections = new Dictionary<string, Stream>(StringComparer.Ordinal);
        try
        {
            foreach (var part in parts) sections.Add(part.Label, File.OpenRead(part.Path));
            return SaveRevisionFingerprint.Compute(format, sections);
        }
        finally { foreach (var stream in sections.Values) stream.Dispose(); }
    }

    private static async Task Exercise(string root, string first, string later, string other, string[] unbound)
    {
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile);
        using (var roster = files.OpenPersonnel()) Enlist(roster, Viewer, Alias);
        var service = Reopen(files);
        var key = new DeploymentKey("verified-save-a", "shared-mission");
        var otherKey = new DeploymentKey("verified-save-b", key.NativeMissionId);
        Check(await Resume(service, first) == null && !File.Exists(files.OperationsPath),
            "A load with no existing bindings opened a new operations database or selected a viewer.");
        var assigned = await service.ResolveAsync(key, Role, MissionEntryKind.Fresh).WaitAsync(Deadline);
        Check(IsAssignment(assigned, key, Viewer, Alias), "The fixture did not persist its fresh raid assignment.");
        using (var operations = files.OpenOperations())
        {
            Check(operations.RecordSaveRevision(first, key) == MutationResult.Applied &&
                operations.RecordSaveRevision(first, key) == MutationResult.Duplicate,
                "The first saved revision did not bind idempotently.");
        }
        foreach (string revision in unbound.Append(later))
            Check(await Resume(service, revision) == null, "A changed or unbound revision selected or restored a viewer.");
        using (var operations = files.OpenOperations())
            Check(operations.RecordSaveRevision(later, key) == MutationResult.Applied, "A second save could not bind to the same raid.");

        using (var roster = files.OpenPersonnel())
        {
            var rename = new PersonnelEntry(Channel, Viewer, "Renamed Viewer", true, tacticalAllowed: true);
            Check(roster.ApplyBatch(new[] { rename }, Roles, new FirstRoleRandom()).Single() == RegistrationOutcome.Updated,
                "The viewer rename was not committed.");
            Enlist(roster, OtherViewer, OtherAlias);
        }
        var persisted = PersonnelRosterReader.Read(files, Roles);
        service = Reopen(PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile));
        Check(persisted.Find(Viewer)?.Alias == "Renamed Viewer" &&
            IsAssignment(await Resume(service, first), key, Viewer, Alias) &&
            IsAssignment(await Resume(service, later), key, Viewer, Alias),
            "Reopening the durable state changed the original assignment or its frozen alias.");

        using (var operations = files.OpenOperations())
        {
            var alternate = operations.ResolveAssignment(otherKey, Role, Roles, () => persisted.Find(OtherViewer));
            Check(IsAssignment(alternate, otherKey, OtherViewer, OtherAlias) &&
                operations.RecordSaveRevision(other, otherKey) == MutationResult.Applied,
                "The fixture did not bind an independent raid in the other lineage.");
            Check(operations.RecordSaveRevision(first.ToUpperInvariant(), otherKey) == MutationResult.Conflict,
                "Equivalent save bytes overwrote or gained a second verified identity.");
        }
        service = Reopen(files);
        using (var operations = files.OpenOperations())
        {
            foreach (var attemptedKey in new[] { key, otherKey })
            {
                var ambiguous = operations.LookupSaveRevision(first);
                Check(ambiguous.Status == SaveRevisionStatus.Ambiguous && ambiguous.Key == null &&
                    operations.RecordSaveRevision(first, attemptedKey) == MutationResult.Conflict,
                    "Reopening or retrying an ambiguous save allowed it to acquire a key.");
            }
            var retried = operations.LookupSaveRevision(first);
            Check(retried.Status == SaveRevisionStatus.Ambiguous && retried.Key == null,
                "A different verified identity cleared the ambiguity after a retry.");
        }
        Check(await Resume(service, first) == null &&
            IsAssignment(await Resume(service, later), key, Viewer, Alias) &&
            IsAssignment(await Resume(service, other), otherKey, OtherViewer, OtherAlias),
            "An ambiguous revision exposed an alias or invalidated independent saved revisions.");

        using (var roster = files.OpenPersonnel())
            Check(roster.ApplyPreference(new PreferenceCommand(Channel, Profile, Viewer, "retire-viewer", 0, PreferenceAction.RetireAll))
                == PreferenceOutcome.Applied, "The fixture did not commit viewer retirement.");
        using (var operations = files.OpenOperations())
            Check(operations.RecordResult(otherKey, new MissionResult(MissionOutcome.Extracted, 0, 20)) == MutationResult.Applied,
                "The fixture did not finalize the independent raid.");
        service = Reopen(files);
        Check(await Resume(service, later) == null && await Resume(service, other) == null,
            "An exact revision exposed a retired viewer or a finalized raid.");
        using (var operations = files.OpenOperations())
        {
            var primary = operations.FindDeployment(key);
            var finished = operations.FindDeployment(otherKey);
            var retiredRevision = operations.LookupSaveRevision(later);
            var finishedRevision = operations.LookupSaveRevision(other);
            var changes = operations.ReadChanges(0, 10);
            Check(IsAssignment(primary, key, Viewer, Alias) && finished?.DisplayAlias == OtherAlias &&
                retiredRevision.Status == SaveRevisionStatus.Bound && key.Equals(retiredRevision.Key) &&
                finishedRevision.Status == SaveRevisionStatus.Bound && otherKey.Equals(finishedRevision.Key) &&
                finished.Result?.Outcome == MissionOutcome.Extracted && changes.Count == 3 &&
                changes.Count(change => change.Kind == OperationChangeKind.Assigned) == 2 &&
                changes.Count(change => change.Kind == OperationChangeKind.Finalized) == 1,
                "Resume, an unknown revision, ambiguity or retirement altered assignment and result accounting.");
        }
    }

    private static void CancelFingerprintDuringRead()
    {
        using var stop = new CancellationTokenSource();
        using var data = new CancelAfterChunk(new byte[1024 * 1024], stop);
        try
        {
            SaveRevisionFingerprint.Compute(Format, new Dictionary<string, Stream> { ["state"] = data }, stop.Token);
            throw new InvalidOperationException("Canceled streaming returned a fingerprint.");
        }
        catch (OperationCanceledException)
        {
            Check(data.CanRead && data.Position > 0 && data.Position < data.Length,
                "Cancellation consumed the entire input or closed the caller's stream.");
        }
    }

    private static MissionAssignmentService Reopen(PersonnelDatabaseFiles files)
    {
        var roster = PersonnelRosterReader.Read(files, Roles);
        return new MissionAssignmentService(files, Roles, PersonnelSource.Twitch, () => roster, _ => ParticipationMode.Automatic);
    }

    private static Task<DeploymentRecord> Resume(MissionAssignmentService service, string fingerprint)
        => service.ResumeFromSaveRevisionAsync(fingerprint, Role).WaitAsync(Deadline);

    private static bool IsAssignment(DeploymentRecord record, DeploymentKey key, string viewer, string alias)
        => record != null && record.Key.Equals(key) && record.ViewerId == viewer && record.RoleId == Role &&
            record.DisplayAlias == alias && record.Result == null;

    private static void Enlist(PersonnelJournal roster, string viewer, string alias)
    {
        var entry = new PersonnelEntry(Channel, viewer, alias, true, tacticalAllowed: true);
        Check(roster.ApplyBatch(new[] { entry }, Roles, new FirstRoleRandom()).Single() == RegistrationOutcome.Created &&
            roster.Find(viewer)?.ServiceRoleId == Role, "The fixture did not commit an eligible tactical clone.");
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private sealed class FirstRoleRandom : Random
    {
        public override int Next(int maxValue) => 0;
    }

    private sealed class CancelAfterChunk : MemoryStream
    {
        private readonly CancellationTokenSource stop;

        internal CancelAfterChunk(byte[] data, CancellationTokenSource stop) : base(data) => this.stop = stop;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, Math.Min(4096, count));
            stop.Cancel();
            return read;
        }
    }
}
