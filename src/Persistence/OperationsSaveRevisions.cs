using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum SaveRevisionStatus { Unknown, Bound, Ambiguous }

    public readonly struct SaveRevisionMatch
    {
        public SaveRevisionStatus Status { get; }
        public DeploymentKey Key { get; }

        internal SaveRevisionMatch(SaveRevisionStatus status, DeploymentKey key = null)
        {
            Status = status;
            Key = key;
        }
    }

    public sealed partial class OperationsDatabase
    {
        private void CreateSaveRevisionSchema()
        {
            store.Execute(@"CREATE TABLE deployment_save_revision (
                fingerprint TEXT NOT NULL PRIMARY KEY CHECK(length(fingerprint)=64 AND fingerprint NOT GLOB '*[^0-9a-f]*'),
                lineage TEXT, mission TEXT,
                CHECK((lineage IS NULL)=(mission IS NULL))) WITHOUT ROWID");
        }

        internal static bool ValidSaveFingerprint(string fingerprint)
        {
            if (fingerprint == null || fingerprint.Length != 64) return false;
            foreach (char digit in fingerprint)
                if ((digit < '0' || digit > '9') && (digit < 'a' || digit > 'f') && (digit < 'A' || digit > 'F'))
                    return false;
            return true;
        }

        // Only the native adapter establishes that these exact save bytes were
        // written for this mission. A conflicting observation keeps the digest
        // as an ambiguous tombstone with no bound key.
        public MutationResult RecordSaveRevision(string fingerprint, DeploymentKey verifiedKey)
        {
            if (!ValidSaveFingerprint(fingerprint) || !ValidKey(verifiedKey)) return MutationResult.Rejected;
            string digest = fingerprint.ToLowerInvariant();
            return store.Transaction(() =>
            {
                var existing = ReadSaveRevision(digest);
                if (existing.Status == SaveRevisionStatus.Ambiguous) return MutationResult.Conflict;
                if (existing.Status == SaveRevisionStatus.Bound)
                {
                    if (verifiedKey.Equals(existing.Key)) return MutationResult.Duplicate;
                    store.Execute("UPDATE deployment_save_revision SET lineage=NULL,mission=NULL WHERE fingerprint=?", digest);
                    return MutationResult.Conflict;
                }
                store.Execute("INSERT INTO deployment_save_revision(fingerprint,lineage,mission) VALUES(?,?,?)",
                    digest, verifiedKey.SaveLineageId, verifiedKey.NativeMissionId);
                return MutationResult.Applied;
            });
        }

        public SaveRevisionMatch LookupSaveRevision(string fingerprint)
            => ValidSaveFingerprint(fingerprint) ? ReadSaveRevision(fingerprint.ToLowerInvariant()) : default;

        private SaveRevisionMatch ReadSaveRevision(string digest)
        {
            var rows = store.Query("SELECT lineage,mission FROM deployment_save_revision WHERE fingerprint=?",
                row => row.IsNull(0) ? new SaveRevisionMatch(SaveRevisionStatus.Ambiguous) :
                    new SaveRevisionMatch(SaveRevisionStatus.Bound, new DeploymentKey(row.GetString(0), row.GetString(1))), digest);
            return rows.Count == 0 ? default : rows[0];
        }

        public DeploymentRecord FindAssignmentForSaveRevision(string fingerprint, string actualCloneRoleId)
        {
            if (!ValidSaveFingerprint(fingerprint) || !ValidId(actualCloneRoleId)) return null;
            // Resolve the save binding and its assignment from one SQLite read snapshot.
            var rows = store.Query(@"SELECT d.lineage,d.mission,d.viewer,d.role,d.outcome,d.kills,d.turns,d.session,d.display_alias
                FROM deployment_save_revision r JOIN deployment d ON d.lineage=r.lineage AND d.mission=r.mission
                WHERE r.fingerprint=?", row => ReadDeployment(row, 0, true), fingerprint.ToLowerInvariant());
            return rows.Count == 0 ? null : ActiveAssignment(rows[0], actualCloneRoleId);
        }
    }
}
