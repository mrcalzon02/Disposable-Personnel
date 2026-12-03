using System;
using System.IO;
using System.Linq;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    // This connection can run alongside the personnel registration worker.
    public sealed class PersonnelCareers : IDisposable
    {
        private readonly SqliteStore database;
        private readonly string channelId;
        private readonly string profileId;

        internal PersonnelCareers(string path, string channelId, string profileId)
        {
            this.channelId = channelId;
            this.profileId = profileId;
            database = new SqliteStore(path);
            try
            {
                database.RequireKind("personnel", channelId, profileId);
                database.Transaction(() =>
                {
                    database.Execute(@"CREATE TABLE IF NOT EXISTS dp_career_missions (
                        mission_key TEXT NOT NULL PRIMARY KEY, viewer_id TEXT NOT NULL, role_id TEXT NOT NULL,
                        outcome INTEGER, kills INTEGER, turns INTEGER)");
                    database.Execute("CREATE INDEX IF NOT EXISTS dp_career_by_viewer ON dp_career_missions(viewer_id)");
                    OperationProjection.Initialize(database);
                });
            }
            catch { database.Dispose(); throw; }
        }

        // Process at most one page, on a background worker.
        public int Project(OperationsDatabase source, int limit = 64)
            => OperationProjection.Apply(database, channelId, profileId, source, limit, Apply);

        private void Apply(OperationChange change)
        {
            var assignment = change.Deployment;
            string key = PersonnelDatabaseFiles.HashPair(assignment.Key.SaveLineageId, assignment.Key.NativeMissionId);
            if (change.Kind == OperationChangeKind.Assigned)
            {
                database.Execute(@"INSERT OR IGNORE INTO dp_career_missions(mission_key,viewer_id,role_id)
                    VALUES(?,?,?)", key, assignment.ViewerId, assignment.RoleId);
                if (database.Scalar(@"SELECT 1 FROM dp_career_missions
                    WHERE mission_key=? AND viewer_id=? AND role_id=?", key, assignment.ViewerId, assignment.RoleId) == null)
                    throw new InvalidDataException("Conflicting career assignment.");
                return;
            }
            if (change.Kind != OperationChangeKind.Finalized || assignment.Result == null)
                throw new InvalidDataException("Unknown career operation.");
            var result = assignment.Result;
            database.Execute(@"UPDATE dp_career_missions SET outcome=?, kills=?, turns=?
                WHERE mission_key=? AND viewer_id=? AND role_id=? AND outcome IS NULL",
                (int)result.Outcome, result.ConfirmedKills, result.SurvivalTurns, key, assignment.ViewerId, assignment.RoleId);
            if (database.Scalar(@"SELECT 1 FROM dp_career_missions WHERE mission_key=? AND viewer_id=?
                AND role_id=? AND outcome=? AND kills IS ? AND turns IS ?", key, assignment.ViewerId, assignment.RoleId,
                (int)result.Outcome, result.ConfirmedKills, result.SurvivalTurns) == null)
                throw new InvalidDataException("Conflicting career result.");
        }

        public CareerTotals GetCareer(string viewerId)
        {
            if (string.IsNullOrWhiteSpace(viewerId)) throw new ArgumentException("Viewer ID required.", nameof(viewerId));
            return database.Query(@"SELECT COUNT(*), COUNT(outcome), COUNT(CASE WHEN outcome=? THEN 1 END),
                COUNT(CASE WHEN outcome=? THEN 1 END), COUNT(CASE WHEN outcome=? THEN 1 END),
                COUNT(CASE WHEN outcome=? THEN 1 END), COALESCE(SUM(kills),0), COUNT(kills), MAX(turns)
                FROM dp_career_missions WHERE viewer_id=?", row => new CareerTotals {
                    Assigned = checked((int)row.GetInt64(0)), Finalized = checked((int)row.GetInt64(1)),
                    Extracted = checked((int)row.GetInt64(2)), Casualties = checked((int)row.GetInt64(3)),
                    Abandoned = checked((int)row.GetInt64(4)), Other = checked((int)row.GetInt64(5)),
                    KnownKills = row.GetInt64(6), DeploymentsWithKnownKills = checked((int)row.GetInt64(7)),
                    LongestKnownTurns = row.IsNull(8) ? (int?)null : checked((int)row.GetInt64(8))
                }, (int)MissionOutcome.Extracted, (int)MissionOutcome.Died, (int)MissionOutcome.Abandoned,
                (int)MissionOutcome.Other, viewerId).Single();
        }

        public void Dispose() => database.Dispose();
    }
}
