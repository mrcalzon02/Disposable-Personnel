using System;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Providers
{
    // A connection-generation lease over the verified broadcaster's registry.
    // The worker callbacks never call presentation code or Unity.
    public sealed class TwitchMissionScope
    {
        private readonly RegistryCoordinator worker;
        private readonly ServiceRoleCatalog roles;
        private readonly Func<bool> active;
        public bool Active => active();
        public MissionAssignmentService Assignments { get; }

        internal TwitchMissionScope(RegistryCoordinator worker, ServiceRoleCatalog roles, Func<bool> active)
        {
            this.worker = worker;
            this.roles = roles;
            this.active = active;
            Assignments = new MissionAssignmentService(worker.DatabaseFiles, roles, PersonnelSource.Twitch,
                () => Active ? worker.ReadIndex : null,
                viewer => Active ? worker.ParticipationFor(viewer) : ParticipationMode.Retired);
        }

        // One indexed lookup and one bounded consent check, not a roster scan.
        public bool CanPresent(DeploymentRecord assignment)
        {
            if (assignment == null || assignment.Result != null || !Active) return false;
            var person = worker.ReadIndex?.Find(assignment.ViewerId);
            return person != null && person.Source == PersonnelSource.Twitch &&
                roles.CanBindTactical(person, assignment.RoleId, ServiceBranch.Clone) &&
                worker.ParticipationFor(person.ViewerId) == ParticipationMode.Automatic && Active;
        }
    }
}
