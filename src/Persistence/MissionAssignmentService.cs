using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum MissionEntryKind { Fresh, Resume }

    // Only the native adapter can establish that the key identifies the active
    // raid and that a native clone supports the requested role. Both roster
    // callbacks run off the game thread and must be safe for worker access.
    public sealed class MissionAssignmentService
    {
        private readonly PersonnelDatabaseFiles files;
        private readonly ServiceRoleCatalog roles;
        private readonly PersonnelSource source;
        private readonly Func<PersonnelReadIndex> committedRoster;
        private readonly Func<string, ParticipationMode> currentParticipation;

        public MissionAssignmentService(PersonnelDatabaseFiles files, ServiceRoleCatalog roles, PersonnelSource source,
            Func<PersonnelReadIndex> committedRoster, Func<string, ParticipationMode> currentParticipation)
        {
            this.files = files ?? throw new ArgumentNullException(nameof(files));
            this.roles = roles ?? throw new ArgumentNullException(nameof(roles));
            if (!Enum.IsDefined(typeof(PersonnelSource), source)) throw new ArgumentOutOfRangeException(nameof(source));
            this.source = source;
            this.committedRoster = committedRoster ?? throw new ArgumentNullException(nameof(committedRoster));
            this.currentParticipation = currentParticipation ?? throw new ArgumentNullException(nameof(currentParticipation));
        }

        // Cancel visibility and pending work on leaving a scene. If a commit has
        // already won the race, it stays durable for the same verified raid key.
        public Task<DeploymentRecord> ResolveAsync(DeploymentKey key, string actualCloneRoleId, MissionEntryKind entry,
            CancellationToken cancellation = default)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (!Enum.IsDefined(typeof(MissionEntryKind), entry)) throw new ArgumentOutOfRangeException(nameof(entry));
            return Task.Run(() => Resolve(key, actualCloneRoleId, entry, cancellation), cancellation);
        }

        // Native marker-based entry. The caller must independently verify the
        // session and active body (or their successful fresh in-memory creation),
        // native load outcome, actual spawned clone role and entry kind.
        public Task<DeploymentRecord> ResolveFromMarkersAsync(string sessionMarker, string dungeonMarker,
            string actualCloneRoleId, MissionEntryKind entry, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(typeof(MissionEntryKind), entry)) throw new ArgumentOutOfRangeException(nameof(entry));
            var key = RaidIdentityMarker.Match(sessionMarker, dungeonMarker);
            return key == null ? Task.FromResult<DeploymentRecord>(null) : ResolveAsync(key, actualCloneRoleId, entry, cancellation);
        }

        // Call only after the native adapter verifies a complete written revision
        // and its raid key. Observing part of a save does not authorize a binding.
        public Task<MutationResult> RecordVerifiedSaveRevisionAsync(DeploymentKey key, string fingerprint,
            CancellationToken cancellation = default)
        {
            return Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (key == null || !OperationsDatabase.ValidId(key.SaveLineageId) ||
                    !OperationsDatabase.ValidId(key.NativeMissionId) || !OperationsDatabase.ValidSaveFingerprint(fingerprint))
                    return MutationResult.Rejected;

                using (var store = files.OpenOperations())
                    return store.RecordSaveRevision(fingerprint, key);
            }, cancellation);
        }

        // Supply the fingerprint of the exact complete native revision that
        // was successfully loaded. A load may only recover a recorded choice.
        public Task<DeploymentRecord> ResumeFromSaveRevisionAsync(string fingerprint, string actualCloneRoleId,
            CancellationToken cancellation = default)
        {
            return Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (!OperationsDatabase.ValidSaveFingerprint(fingerprint) || !SupportsRole(actualCloneRoleId) ||
                    !File.Exists(files.OperationsPath)) return null;

                DeploymentRecord assignment;
                using (var store = files.OpenOperations())
                    assignment = store.FindAssignmentForSaveRevision(fingerprint, actualCloneRoleId);
                return VisibleAssignment(assignment, actualCloneRoleId, cancellation);
            }, cancellation);
        }

        private DeploymentRecord Resolve(DeploymentKey key, string actualRoleId, MissionEntryKind entry,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!OperationsDatabase.ValidId(key.SaveLineageId) || !OperationsDatabase.ValidId(key.NativeMissionId)) return null;
            if (!SupportsRole(actualRoleId)) return null;
            if (entry == MissionEntryKind.Resume && !File.Exists(files.OperationsPath)) return null;

            Func<PersonnelEntry> select = null;
            if (entry == MissionEntryKind.Fresh) select = () =>
            {
                cancellation.ThrowIfCancellationRequested();
                return Choose(actualRoleId, cancellation);
            };

            DeploymentRecord assignment;
            using (var store = files.OpenOperations())
                assignment = store.ResolveAssignment(key, actualRoleId, roles, select);
            return VisibleAssignment(assignment, actualRoleId, cancellation);
        }

        private bool SupportsRole(string id)
        {
            var role = roles.Find(id);
            return role != null && role.Branch == ServiceBranch.Clone && role.Available && role.TacticalSupported;
        }

        private DeploymentRecord VisibleAssignment(DeploymentRecord assignment, string actualRoleId, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            // Retirement, a pending restriction or an incompatible role hides
            // the name without rewriting the historical assignment receipt.
            bool visible = assignment != null && CanBind(ScopedRoster()?.Find(assignment.ViewerId), actualRoleId);
            cancellation.ThrowIfCancellationRequested();
            return visible ? assignment : null;
        }

        private PersonnelReadIndex ScopedRoster()
        {
            var roster = committedRoster();
            return roster != null && roster.ChannelId == files.ChannelId && roster.ProfileId == files.ProfileId ? roster : null;
        }

        private bool CanBind(PersonnelEntry candidate, string actualRoleId) => candidate != null && candidate.Source == source &&
            roles.CanBindTactical(candidate, actualRoleId, ServiceBranch.Clone) &&
            currentParticipation(candidate.ViewerId) == ParticipationMode.Automatic;

        private PersonnelEntry Choose(string actualRoleId, CancellationToken cancellation)
        {
            var roster = ScopedRoster();
            if (roster == null) return null;
            PersonnelEntry selected = null;
            int eligible = 0;
            var random = new Random(Guid.NewGuid().GetHashCode());
            foreach (var candidate in roster.EntriesForRole(actualRoleId))
            {
                cancellation.ThrowIfCancellationRequested();
                if (CanBind(candidate, actualRoleId) && random.Next(++eligible) == 0) selected = candidate;
            }
            // Recheck the winning viewer in case a restriction arrived during
            // selection. A late opt-out never triggers a second draw.
            return selected != null && CanBind(ScopedRoster()?.Find(selected.ViewerId), actualRoleId) ? selected : null;
        }
    }
}
