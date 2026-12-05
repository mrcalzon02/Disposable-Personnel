using System;
using System.Threading.Tasks;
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
        private readonly MissionResultService results;

        internal TwitchMissionScope(RegistryCoordinator worker, ServiceRoleCatalog roles, Func<bool> active)
        {
            this.worker = worker;
            this.roles = roles;
            this.active = active;
            results = new MissionResultService(worker.DatabaseFiles);
            Assignments = new MissionAssignmentService(worker.DatabaseFiles, roles, PersonnelSource.Twitch,
                () => Active ? worker.ReadIndex : null,
                viewer => Active ? worker.ParticipationFor(viewer) : ParticipationMode.Retired);
        }

        // Called only after the native processor succeeds. The permission
        // check happens before queueing; the worker then settles that exact
        // committed receipt without depending on a surviving game scene.
        public Task<MutationResult> RecordTerminalAsync(DeploymentRecord assignment, MissionResult result)
            => result != null && CanPresent(assignment) ? results.RecordAssignmentAsync(assignment, result) :
                Task.FromResult(MutationResult.Rejected);

        // One indexed lookup and one bounded consent check, not a roster scan.
        public bool CanPresent(DeploymentRecord assignment) => PresentPerson(assignment) != null;

        public PersonnelEntry PresentPerson(DeploymentRecord assignment)
        {
            if (assignment == null || assignment.Result != null || !Active) return null;
            var person = worker.ReadIndex?.Find(assignment.ViewerId);
            return person != null && person.Source == PersonnelSource.Twitch &&
                roles.CanBindTactical(person, assignment.RoleId, ServiceBranch.Clone) &&
                worker.ParticipationFor(person.ViewerId) == ParticipationMode.Automatic && Active ? person : null;
        }
    }
}
