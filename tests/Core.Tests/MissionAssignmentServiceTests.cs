using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class MissionAssignmentServiceTests
{
    private const string Channel = "fixture-channel", Role = "clone.assault", OtherRole = "clone.scout";
    private const string Selected = "selected-viewer", OriginalAlias = "Original Alias";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
        new ServiceRole(Role, "Assault clone", ServiceBranch.Clone, true, true, true),
        new ServiceRole(OtherRole, "Scout clone", ServiceBranch.Clone, true, true, true)
    });

    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("dp-mission-assignment-").FullName;
        try { Exercise(root).GetAwaiter().GetResult(); }
        finally { Directory.Delete(root, true); }
    }

    private static async Task Exercise(string root)
    {
        var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, "profile");
        using (var owner = files.OpenPersonnel())
        {
            Enlist(owner, "crew-only", "Crew Only", Role);
            Apply(owner, "crew-only", PreferenceAction.DisallowTactical, 1);
            Enlist(owner, "retired", "Retired", Role);
            Apply(owner, "retired", PreferenceAction.Retire, 1);
            Enlist(owner, "wrong-role", "Wrong Role", OtherRole);
            Enlist(owner, OfflineNames.IdPrefix + "wrong-source", "Wrong Source", Role, PersonnelSource.Offline);
            Enlist(owner, "pending", "Pending Restriction", Role);
        }

        var pending = new Dictionary<string, ParticipationMode>(StringComparer.Ordinal)
        {
            ["pending"] = ParticipationMode.CrewOnly
        };
        var committed = PersonnelRosterReader.Read(files, Roles);
        ParticipationMode Current(string viewerId) => pending.TryGetValue(viewerId, out var mode) ? mode : ParticipationMode.Automatic;
        MissionAssignmentService Reopen() => new MissionAssignmentService(files, Roles, PersonnelSource.Twitch, () => committed, Current);

        var service = Reopen();
        var unnamed = new DeploymentKey("save-a", "unnamed");
        Check(await Resolve(service, unnamed, MissionEntryKind.Fresh) == null,
            "Fresh selection ignored source, exact role, eligibility, consent or a pending restriction.");

        using (var owner = files.OpenPersonnel()) Enlist(owner, Selected, OriginalAlias, Role);
        committed = PersonnelRosterReader.Read(files, Roles);
        service = Reopen();
        Check(await Resolve(service, unnamed, MissionEntryKind.Fresh) == null &&
            await Resolve(service, unnamed, MissionEntryKind.Resume) == null,
            "A persisted unnamed mission retroactively recruited an eligible viewer.");

        var key = new DeploymentKey("save-a", "mission-a");
        var unknown = new DeploymentKey(key.SaveLineageId, "unknown-mission");
        var wrongSave = new DeploymentKey("save-b", key.NativeMissionId);
        Check(await Resolve(service, unknown, MissionEntryKind.Resume) == null,
            "An unknown resumed mission selected a new viewer.");
        Check(IsOriginal(await Resolve(service, key, MissionEntryKind.Fresh), key),
            "Fresh selection did not persist the eligible exact-role viewer and alias.");

        using (var owner = files.OpenPersonnel())
        {
            var renamed = new PersonnelEntry(Channel, Selected, "Renamed Viewer", true, tacticalAllowed: true);
            Check(owner.ApplyBatch(new[] { renamed }, Roles, new Random(1)).Single() == RegistrationOutcome.Updated,
                "The fixture rename was not committed.");
            Enlist(owner, "replacement", "Undrawn Replacement", Role);
        }
        committed = PersonnelRosterReader.Read(files, Roles);
        service = Reopen();
        Check(committed.Find(Selected)?.Alias == "Renamed Viewer" &&
            IsOriginal(await Resolve(service, new DeploymentKey(key.SaveLineageId, key.NativeMissionId), MissionEntryKind.Resume), key) &&
            IsOriginal(await Resolve(service, key, MissionEntryKind.Fresh), key),
            "Reload or duplicate fresh entry changed the selected viewer or frozen alias.");
        Check(await Resolve(service, wrongSave, MissionEntryKind.Resume) == null &&
            await Resolve(service, key, MissionEntryKind.Resume, OtherRole) == null &&
            await Resolve(service, key, MissionEntryKind.Fresh, OtherRole) == null,
            "A different lineage or native clone role reused or replaced the assignment.");
        var offline = new MissionAssignmentService(files, Roles, PersonnelSource.Offline, () => committed, Current);
        Check(await Resolve(offline, key, MissionEntryKind.Resume) == null,
            "An offline roster exposed an assignment from the Twitch source.");

        pending[Selected] = ParticipationMode.Retired;
        Check(await Resolve(service, key, MissionEntryKind.Resume) == null &&
            await Resolve(service, key, MissionEntryKind.Fresh) == null,
            "A pending opt-out exposed the active alias or rerolled to another viewer.");
        using (var owner = files.OpenPersonnel()) Apply(owner, Selected, PreferenceAction.RetireAll, 0);
        committed = PersonnelRosterReader.Read(files, Roles);
        pending.Remove(Selected);
        Check(await Resolve(Reopen(), key, MissionEntryKind.Resume) == null,
            "Committed retirement did not hide the existing alias after restart.");

        var other = PersonnelDatabaseFiles.InApplicationData(root, Channel, "another-profile");
        var wrongScope = new MissionAssignmentService(other, Roles, PersonnelSource.Twitch, () => committed, Current);
        Check(await Resolve(wrongScope, key, MissionEntryKind.Resume) == null &&
            await Resolve(wrongScope, new DeploymentKey("foreign", "roster"), MissionEntryKind.Fresh) == null,
            "A profile read another profile's operations receipt or roster.");
        using (var owner = other.OpenPersonnel()) Enlist(owner, "other-profile-viewer", "Other Profile", Role);
        var otherRoster = PersonnelRosterReader.Read(other, Roles);
        var otherService = new MissionAssignmentService(other, Roles, PersonnelSource.Twitch, () => otherRoster, Current);
        var isolated = await Resolve(otherService, key, MissionEntryKind.Fresh);
        Check(isolated?.ViewerId == "other-profile-viewer", "The same save and mission key conflicted across profiles.");

        using var operations = files.OpenOperations();
        var changes = operations.ReadChanges(0, 16);
        Check(IsOriginal(operations.FindDeployment(key), key), "Replay or opt-out modified the original assignment receipt.");
        Check(changes.Count == 1 && changes[0].Kind == OperationChangeKind.Assigned && IsOriginal(changes[0].Deployment, key),
            "The operations stream did not carry exactly one original, unfinalized assignment.");
        Check(operations.FindDeployment(unnamed) == null && operations.FindDeployment(unknown) == null &&
            operations.FindDeployment(wrongSave) == null, "The service wrote an assignment for an unnamed or mismatched mission.");
    }

    private static Task<DeploymentRecord> Resolve(MissionAssignmentService service, DeploymentKey key,
        MissionEntryKind entry, string role = Role) => service.ResolveAsync(key, role, entry).WaitAsync(Deadline);

    private static bool IsOriginal(DeploymentRecord record, DeploymentKey key) => record != null &&
        record.Key.Equals(key) && record.ViewerId == Selected && record.RoleId == Role &&
        record.DisplayAlias == OriginalAlias && record.Result == null && record.SessionId == null;

    private static void Enlist(PersonnelJournal owner, string id, string alias, string role, PersonnelSource source = PersonnelSource.Twitch)
    {
        var draft = new ServiceRoleCatalog(new[] { Roles.Find(ServiceRole.CrewId), Roles.Find(role) });
        var entry = new PersonnelEntry(owner.ChannelId, id, alias, true, source: source, tacticalAllowed: true);
        Check(owner.ApplyBatch(new[] { entry }, draft, new PickFirstRole()).Single() == RegistrationOutcome.Created &&
            owner.Find(id)?.ServiceRoleId == role, "The fixture did not commit its intended clone role.");
    }

    private static void Apply(PersonnelJournal owner, string viewer, PreferenceAction action, long revision)
    {
        var command = new PreferenceCommand(owner.ChannelId, owner.ProfileId, viewer, "preference-" + viewer, revision, action);
        Check(owner.ApplyPreference(command) == PreferenceOutcome.Applied, "The fixture did not commit its intended restriction.");
    }

    private sealed class PickFirstRole : Random
    {
        // Each seed catalog has only one clone type and puts that branch before crew.
        public override int Next(int maxValue) => 0;
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
