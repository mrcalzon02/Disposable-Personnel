using System;
using System.IO;
using System.Linq;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class RaidIdentityMarkerTests
{
    internal static void Run()
    {
        var campaign = Guid.NewGuid();
        var first = RaidIdentityMarker.CreateFresh(campaign);
        var next = RaidIdentityMarker.CreateFresh(campaign);
        var other = RaidIdentityMarker.CreateFresh(Guid.NewGuid());
        string marker = first.Encode();
        var key = RaidIdentityMarker.Match(marker, marker);
        Check(key != null && key.SaveLineageId == campaign.ToString("N") &&
            key.NativeMissionId == first.RaidId.ToString("N") && first.RaidId != next.RaidId,
            "Fresh marker does not encode an independent raid under the campaign.");
        Check(RaidIdentityMarker.TryRead(marker, out var parsed) && parsed.Encode() == marker,
            "Marker round trip failed.");
        foreach (string invalid in new[] { null, "", marker + "x", marker.ToUpperInvariant(),
            "dp2:" + marker.Substring(4), "dp1:" + Guid.Empty.ToString("N") + ":" + first.RaidId.ToString("N"),
            "dp1:" + campaign.ToString("N") + ":" + Guid.Empty.ToString("N"), next.Encode(), other.Encode() })
            Check(RaidIdentityMarker.Match(marker, invalid) == null && RaidIdentityMarker.Match(invalid, marker) == null,
                "Mixed, missing or invalid native marker matched.");

        string root = Directory.CreateTempSubdirectory("dp-marker-").FullName;
        try
        {
            const string role = "clone.fixture";
            var roles = new ServiceRoleCatalog(new[] {
                new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
                new ServiceRole(role, "Fixture clone", ServiceBranch.Clone, true, true, true) });
            var files = PersonnelDatabaseFiles.InApplicationData(root, "channel", "profile");
            using (var owner = files.OpenPersonnel())
            {
                owner.ApplyBatch(new[] { new PersonnelEntry("channel", "viewer", "Fixture Viewer", true,
                    tacticalAllowed: true) }, roles, new PickClone());
                Check(owner.Find("viewer")?.ServiceRoleId == role, "Fixture selected incorrect role.");
            }
            var roster = PersonnelRosterReader.Read(files, roles);
            MissionAssignmentService Open() => new MissionAssignmentService(files, roles, PersonnelSource.Twitch,
                () => roster, _ => ParticipationMode.Automatic);
            var service = Open();
            Check(service.ResolveFromMarkersAsync(marker, next.Encode(), role, MissionEntryKind.Fresh).GetAwaiter().GetResult() == null &&
                !File.Exists(files.OperationsPath), "Mixed native evidence created an operations store.");
            Check(service.ResolveFromMarkersAsync(marker, marker, role, MissionEntryKind.Resume).GetAwaiter().GetResult() == null &&
                !File.Exists(files.OperationsPath), "Unknown save resumed by selecting a viewer.");
            var assignment = service.ResolveFromMarkersAsync(marker, marker, role, MissionEntryKind.Fresh).GetAwaiter().GetResult();
            Check(assignment?.ViewerId == "viewer" && key.Equals(assignment.Key), "Fresh verified pair did not assign.");
            var resumed = Open().ResolveFromMarkersAsync(marker, marker, role, MissionEntryKind.Resume).GetAwaiter().GetResult();
            Check(resumed?.ViewerId == assignment.ViewerId && resumed.DisplayAlias == assignment.DisplayAlias,
                "Matched pair did not recover the same assignment after reopening.");
            var results = new MissionResultService(files);
            var result = new MissionResult(MissionOutcome.Extracted, null, 20);
            Check(results.RecordFromMarkersAsync(MissionProgressKind.VerifiedTerminal, marker, next.Encode(), result).GetAwaiter().GetResult()
                == MutationResult.Rejected, "Mismatched markers finalized an assignment.");
            Check(results.RecordFromMarkersAsync(MissionProgressKind.FloorTransition, marker, marker, result).GetAwaiter().GetResult()
                == MutationResult.Rejected, "Floor transition finalized an assignment.");
            Check(results.RecordFromMarkersAsync(MissionProgressKind.VerifiedTerminal, marker, marker, result).GetAwaiter().GetResult()
                == MutationResult.Applied, "Verified terminal result did not commit.");
            Check(results.RecordFromMarkersAsync(MissionProgressKind.VerifiedTerminal, marker, marker, result).GetAwaiter().GetResult()
                == MutationResult.Duplicate, "Terminal replay counted twice.");
            using var store = files.OpenOperations();
            Check(store.ReadChanges(0, 16).Count == 2, "Expected exactly one assignment and one terminal receipt.");
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class PickClone : Random
    {
        public override int Next(int maxValue) => 0;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
