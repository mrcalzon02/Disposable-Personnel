using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum MissionProgressKind { Unverified, FloorTransition, Resume, VerifiedTerminal }

    public sealed class MissionResultService
    {
        private const int ProjectionPageSize = 64;
        private readonly PersonnelDatabaseFiles files;

        public MissionResultService(PersonnelDatabaseFiles files)
        {
            this.files = files ?? throw new ArgumentNullException(nameof(files));
        }

        // The adapter must confirm both the terminal outcome and the active
        // raid key before supplying VerifiedTerminal. Commit the operations
        // receipt independently of the HR projection.
        public Task<MutationResult> RecordAsync(MissionProgressKind progress, DeploymentKey verifiedKey,
            MissionResult verifiedResult, string sessionId = null, CancellationToken cancellation = default)
        {
            return Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (progress != MissionProgressKind.VerifiedTerminal || verifiedKey == null || verifiedResult == null ||
                    !OperationsDatabase.ValidId(verifiedKey.SaveLineageId) || !OperationsDatabase.ValidId(verifiedKey.NativeMissionId) ||
                    (sessionId != null && !OperationsDatabase.ValidId(sessionId)) || !File.Exists(files.OperationsPath))
                    return MutationResult.Rejected;

                using (var operations = files.OpenOperations())
                {
                    cancellation.ThrowIfCancellationRequested();
                    return operations.RecordResult(verifiedKey, verifiedResult, sessionId);
                }
            }, cancellation);
        }

        // Native dispatch has captured an existing assignment and the final
        // processor has succeeded. Preserve that exact viewer and role, even
        // if the scene is destroyed before the asynchronous transaction runs.
        public Task<MutationResult> RecordAssignmentAsync(DeploymentRecord assignment, MissionResult verifiedResult,
            CancellationToken cancellation = default)
        {
            return Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (assignment == null || assignment.Result != null || verifiedResult == null ||
                    !File.Exists(files.OperationsPath)) return MutationResult.Rejected;
                using (var operations = files.OpenOperations())
                {
                    cancellation.ThrowIfCancellationRequested();
                    return operations.RecordResultForAssignment(assignment, verifiedResult);
                }
            }, cancellation);
        }

        // Only independently matched native markers and a verified terminal
        // event may address the same durable assignment receipt.
        public Task<MutationResult> RecordFromMarkersAsync(MissionProgressKind progress, string sessionMarker,
            string dungeonMarker, MissionResult verifiedResult, string sessionId = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            var key = RaidIdentityMarker.Match(sessionMarker, dungeonMarker);
            return key == null ? Task.FromResult(MutationResult.Rejected) :
                RecordAsync(progress, key, verifiedResult, sessionId, cancellation);
        }

        // Synchronize committed receipts before reading the dossier. A read
        // interrupted between pages can continue from the persisted cursor.
        public Task<CareerTotals> ReadCareerAsync(string viewerId, CancellationToken cancellation = default)
        {
            if (!OperationsDatabase.ValidId(viewerId)) throw new ArgumentException("Viewer ID required.", nameof(viewerId));
            return Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                bool hasOperations = File.Exists(files.OperationsPath);
                if (!hasOperations && !File.Exists(files.PersonnelPath)) return new CareerTotals();
                using (var careers = files.OpenCareers())
                {
                    if (hasOperations)
                    {
                        using (var operations = files.OpenOperations())
                        {
                            do { cancellation.ThrowIfCancellationRequested(); }
                            while (careers.Project(operations, ProjectionPageSize) == ProjectionPageSize);
                        }
                    }
                    cancellation.ThrowIfCancellationRequested();
                    return careers.GetCareer(viewerId);
                }
            }, cancellation);
        }
    }
}
