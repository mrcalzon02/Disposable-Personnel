using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public sealed class DeploymentRecord
    {
        public DeploymentKey Key { get; }
        public string ViewerId { get; }
        public string RoleId { get; }
        public string DisplayAlias { get; }
        public MissionResult Result { get; }
        public string SessionId { get; }

        internal DeploymentRecord(DeploymentKey key, string viewerId, string roleId, MissionResult result, string sessionId,
            string displayAlias = null)
        {
            Key = key;
            ViewerId = viewerId;
            RoleId = roleId;
            DisplayAlias = displayAlias;
            Result = result;
            SessionId = sessionId;
        }
    }

    public enum OperationChangeKind { Assigned = 1, Finalized = 2 }

    public sealed class OperationChange
    {
        public long Sequence { get; }
        public string EventId { get; }
        public OperationChangeKind Kind { get; }
        public DeploymentRecord Deployment { get; }

        internal OperationChange(long sequence, string eventId, OperationChangeKind kind, DeploymentRecord deployment)
        {
            Sequence = sequence;
            EventId = eventId;
            Kind = kind;
            Deployment = deployment;
        }
    }

    // Counts reflect only verified movements. They never authorize creation or return of native stock.
    public sealed class SupplyLotRecord
    {
        private readonly int[] quantities;
        public string ProvenanceId { get; }
        public int Issued { get; }

        internal SupplyLotRecord(string provenanceId, int issued, int[] quantities)
        {
            ProvenanceId = provenanceId;
            Issued = issued;
            this.quantities = quantities;
        }

        public int Quantity(SupplyBucket bucket)
        {
            if (!Enum.IsDefined(typeof(SupplyBucket), bucket)) throw new ArgumentOutOfRangeException(nameof(bucket));
            return quantities[(int)bucket];
        }
    }

    // One profile-scoped file. Every mission and supply key includes its save lineage.
    // Call these synchronous methods on a persistence worker.
    public sealed partial class OperationsDatabase : IDisposable
    {
        public const int MaximumPageSize = 512;
        private readonly SqliteStore store;
        private static readonly string[] BucketColumns =
            { "linked", "examined", "reclaimed", "extracted", "lost", "unresolved" };
        public string ChannelId { get; }
        public string ProfileId { get; }
        public string DatabaseId { get; }

        public OperationsDatabase(string path, string channelId, string profileId)
        {
            store = new SqliteStore(path);
            try
            {
                ChannelId = channelId;
                ProfileId = profileId;
                DatabaseId = store.RequireKind("operations", channelId, profileId);
                store.Transaction(() =>
                {
                    long version = (long)store.Scalar("PRAGMA user_version");
                    if (version == 3) return;
                    if (version < 0 || version > 2) throw new InvalidDataException("Unsupported database schema version.");
                    if (version == 0) CreateInitialOperationsSchema();
                    if (version < 2)
                    {
                        store.Execute("ALTER TABLE deployment ADD COLUMN display_alias TEXT");
                        store.Execute(@"CREATE TABLE deployment_no_assignment (
                            lineage TEXT NOT NULL, mission TEXT NOT NULL, PRIMARY KEY(lineage,mission)) WITHOUT ROWID");
                    }
                    CreateSaveRevisionSchema();
                    store.Execute("PRAGMA user_version=3");
                });
                InitializeInterventions();
            }
            catch { store.Dispose(); throw; }
        }

        private void CreateInitialOperationsSchema()
        {
            store.Execute(@"CREATE TABLE IF NOT EXISTS deployment (
                lineage TEXT NOT NULL, mission TEXT NOT NULL, viewer TEXT NOT NULL, role TEXT NOT NULL,
                outcome INTEGER, kills INTEGER, turns INTEGER, session TEXT,
                PRIMARY KEY(lineage,mission), CHECK(outcome IS NULL OR outcome BETWEEN 0 AND 3),
                CHECK (outcome IS NOT NULL OR session IS NULL))");
            store.Execute(@"CREATE TABLE IF NOT EXISTS deployment_change (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL UNIQUE,
                kind INTEGER NOT NULL CHECK(kind IN (1,2)), lineage TEXT NOT NULL, mission TEXT NOT NULL,
                UNIQUE(lineage,mission,kind), FOREIGN KEY(lineage,mission) REFERENCES deployment(lineage,mission))");
            store.Execute(@"CREATE TABLE IF NOT EXISTS supply_lot (
                lineage TEXT NOT NULL, mission TEXT NOT NULL, lot TEXT NOT NULL, provenance TEXT NOT NULL,
                issued INTEGER NOT NULL CHECK(issued>0), linked INTEGER NOT NULL CHECK(linked>=0),
                examined INTEGER NOT NULL DEFAULT 0 CHECK(examined>=0), reclaimed INTEGER NOT NULL DEFAULT 0 CHECK(reclaimed>=0),
                extracted INTEGER NOT NULL DEFAULT 0 CHECK(extracted>=0), lost INTEGER NOT NULL DEFAULT 0 CHECK(lost>=0),
                unresolved INTEGER NOT NULL DEFAULT 0 CHECK(unresolved>=0), PRIMARY KEY(lineage,mission,lot),
                CHECK (issued=linked+examined+reclaimed+extracted+lost+unresolved))");
            store.Execute(@"CREATE TABLE IF NOT EXISTS supply_move (
                lineage TEXT NOT NULL, mission TEXT NOT NULL, lot TEXT NOT NULL, receipt TEXT NOT NULL,
                source INTEGER NOT NULL, destination INTEGER NOT NULL, quantity INTEGER NOT NULL CHECK(quantity>0),
                PRIMARY KEY(lineage,mission,lot,receipt),
                FOREIGN KEY(lineage,mission,lot) REFERENCES supply_lot(lineage,mission,lot))");
        }

        internal static bool ValidId(string value) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && value.IndexOf('\0') < 0;

        private static bool ValidKey(DeploymentKey key) =>
            key != null && ValidId(key.SaveLineageId) && ValidId(key.NativeMissionId);

        internal static bool SameResult(MissionResult left, MissionResult right) =>
            left.Outcome == right.Outcome && left.ConfirmedKills == right.ConfirmedKills &&
            left.SurvivalTurns == right.SurvivalTurns;

        private static int? NullableInt(SqliteRow row, int i) =>
            row.IsNull(i) ? (int?)null : checked((int)row.GetInt64(i));

        private static DeploymentRecord ReadDeployment(SqliteRow row, int i, bool includeResult)
        {
            MissionResult result = null;
            string session = null;
            if (includeResult && !row.IsNull(i+4))
            {
                result = new MissionResult((MissionOutcome)row.GetInt64(i+4), NullableInt(row,i+5), NullableInt(row,i+6));
                session = row.IsNull(i+7) ? null : row.GetString(i+7);
            }
            return new DeploymentRecord(new DeploymentKey(row.GetString(i), row.GetString(i+1)),
                row.GetString(i+2), row.GetString(i+3), result, session, row.GetString(i+8));
        }

        public DeploymentRecord FindDeployment(DeploymentKey key)
        {
            if (!ValidKey(key)) throw new ArgumentException("Valid save and mission IDs are required.", nameof(key));
            var rows = store.Query(@"SELECT lineage,mission,viewer,role,outcome,kills,turns,session,display_alias
                FROM deployment WHERE lineage=? AND mission=?", row => ReadDeployment(row, 0, true),
                key.SaveLineageId, key.NativeMissionId);
            return rows.Count == 0 ? null : rows[0];
        }

        private void AppendChange(DeploymentKey key, OperationChangeKind kind)
        {
            store.Execute("INSERT INTO deployment_change(event_id,kind,lineage,mission) VALUES(?,?,?,?)",
                Guid.NewGuid().ToString("N"), (int)kind, key.SaveLineageId, key.NativeMissionId);
        }

        private bool HasNoAssignment(DeploymentKey key) => store.Scalar(
            "SELECT 1 FROM deployment_no_assignment WHERE lineage=? AND mission=?", key.SaveLineageId, key.NativeMissionId) != null;

        private void InsertAssignment(DeploymentKey key, string viewerId, string roleId, string displayAlias = null)
        {
            store.Execute("INSERT INTO deployment(lineage,mission,viewer,role,display_alias) VALUES(?,?,?,?,?)",
                key.SaveLineageId, key.NativeMissionId, viewerId, roleId, displayAlias);
            AppendChange(key, OperationChangeKind.Assigned);
        }

        private static bool SafeDisplayAlias(string value)
        {
            if (value == null || value.Length > OfflineNames.MaximumAliasLength || !PersonnelJournal.ValidScopeId(value)) return false;
            for (int index = 0; index < value.Length; index++)
            {
                var category = CharUnicodeInfo.GetUnicodeCategory(value, index);
                if (category == UnicodeCategory.Format || category == UnicodeCategory.LineSeparator ||
                    category == UnicodeCategory.ParagraphSeparator) return false;
                if (char.IsHighSurrogate(value[index])) index++;
            }
            return true;
        }

        // The selector reads a local, already authorized recruitment snapshot.
        // It runs at most once per persisted decision and must not call the game or another store.
        public DeploymentRecord ResolveAssignment(DeploymentKey key, string actualCloneRoleId, ServiceRoleCatalog roles,
            Func<PersonnelEntry> selectEligibleViewer = null)
        {
            if (!ValidKey(key) || !ValidId(actualCloneRoleId)) return null;
            if (selectEligibleViewer == null) return ActiveAssignment(FindDeployment(key), actualCloneRoleId);

            return store.Transaction(() =>
            {
                var existing = FindDeployment(key);
                if (existing != null) return ActiveAssignment(existing, actualCloneRoleId);
                var role = roles?.Find(actualCloneRoleId);
                if (role == null || role.Branch != ServiceBranch.Clone || !role.Available || !role.TacticalSupported ||
                    HasNoAssignment(key)) return null;
                var person = selectEligibleViewer();
                if (person == null || person.ChannelId != ChannelId || !PersonnelJournal.ValidScopeId(person.ViewerId) ||
                    !roles.CanBindTactical(person, actualCloneRoleId, ServiceBranch.Clone) || !SafeDisplayAlias(person.Alias))
                {
                    // Freeze the base name too. Replayed fresh notifications must not retrofit a viewer.
                    store.Execute("INSERT INTO deployment_no_assignment(lineage,mission) VALUES(?,?)",
                        key.SaveLineageId, key.NativeMissionId);
                    return null;
                }
                InsertAssignment(key, person.ViewerId, actualCloneRoleId, person.Alias);
                return new DeploymentRecord(key, person.ViewerId, actualCloneRoleId, null, null, person.Alias);
            });
        }

        private static DeploymentRecord ActiveAssignment(DeploymentRecord record, string roleId)
            => record != null && record.RoleId == roleId && record.Result == null && SafeDisplayAlias(record.DisplayAlias) ? record : null;

        public MutationResult RecordAssignment(DeploymentKey key, PersonnelEntry person, ServiceRoleCatalog catalog,
            string actualCloneRoleId)
        {
            if (!ValidKey(key) || person == null || person.ChannelId != ChannelId ||
                !ValidId(person.ViewerId) || !ValidId(actualCloneRoleId)) return MutationResult.Rejected;
            return store.Transaction(() =>
            {
                var existing = FindDeployment(key);
                if (existing != null)
                    return existing.ViewerId == person.ViewerId && existing.RoleId == actualCloneRoleId
                        ? MutationResult.Duplicate : MutationResult.Conflict;
                if (catalog == null || !catalog.CanBindTactical(person, actualCloneRoleId, ServiceBranch.Clone) || HasNoAssignment(key))
                    return MutationResult.Rejected;
                InsertAssignment(key, person.ViewerId, actualCloneRoleId);
                return MutationResult.Applied;
            });
        }

        public MutationResult RecordResult(DeploymentKey key, MissionResult result, string sessionId = null)
            => RecordResultCore(key, result, sessionId, null);

        // The captured assignment is rechecked in the same transaction that
        // finalizes it. A stale or differently scoped viewer/role cannot settle it.
        public MutationResult RecordResultForAssignment(DeploymentRecord expected, MissionResult result, string sessionId = null)
            => expected == null ? MutationResult.Rejected : RecordResultCore(expected.Key, result, sessionId, expected);

        private MutationResult RecordResultCore(DeploymentKey key, MissionResult result, string sessionId, DeploymentRecord expected)
        {
            if (!ValidKey(key) || result == null || (sessionId != null && !ValidId(sessionId))) return MutationResult.Rejected;
            return store.Transaction(() =>
            {
                var existing = FindDeployment(key);
                if (existing == null || (expected != null && (existing.ViewerId != expected.ViewerId ||
                    existing.RoleId != expected.RoleId || existing.DisplayAlias != expected.DisplayAlias))) return MutationResult.Rejected;
                if (existing.Result != null)
                    return SameResult(existing.Result, result) && existing.SessionId == sessionId
                        ? MutationResult.Duplicate : MutationResult.Conflict;
                store.Execute("UPDATE deployment SET outcome=?,kills=?,turns=?,session=? WHERE lineage=? AND mission=?",
                    (int)result.Outcome, result.ConfirmedKills, result.SurvivalTurns, sessionId,
                    key.SaveLineageId, key.NativeMissionId);
                AppendChange(key, OperationChangeKind.Finalized);
                return MutationResult.Applied;
            });
        }

        public List<OperationChange> ReadChanges(long afterSequence, int limit)
        {
            if (afterSequence < 0) throw new ArgumentOutOfRangeException(nameof(afterSequence));
            if (limit < 1 || limit > MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(limit));
            return store.Query(@"SELECT c.sequence,c.event_id,c.kind,d.lineage,d.mission,d.viewer,d.role,
                d.outcome,d.kills,d.turns,d.session,d.display_alias FROM deployment_change c JOIN deployment d
                ON d.lineage=c.lineage AND d.mission=c.mission WHERE c.sequence>? ORDER BY c.sequence LIMIT ?", row =>
                {
                    var kind = (OperationChangeKind)row.GetInt64(2);
                    return new OperationChange(row.GetInt64(0), row.GetString(1), kind,
                        ReadDeployment(row, 3, kind == OperationChangeKind.Finalized));
                }, afterSequence, limit);
        }

        public bool HasChange(long sequence, string eventId) => sequence > 0 && ValidId(eventId) &&
            store.Scalar("SELECT 1 FROM deployment_change WHERE sequence=? AND event_id=?", sequence, eventId) != null;

        public MutationResult RecordIssue(DeploymentKey key, string lotId, string provenanceId, int verifiedIssued)
        {
            if (!ValidKey(key) || !ValidId(lotId) || !ValidId(provenanceId) || verifiedIssued <= 0)
                return MutationResult.Rejected;
            return store.Transaction(() =>
            {
                var existing = FindLot(key, lotId);
                if (existing != null)
                    return existing.ProvenanceId == provenanceId && existing.Issued == verifiedIssued
                        ? MutationResult.Duplicate : MutationResult.Conflict;
                store.Execute(@"INSERT INTO supply_lot(lineage,mission,lot,provenance,issued,linked)
                    VALUES(?,?,?,?,?,?)", key.SaveLineageId, key.NativeMissionId, lotId, provenanceId,
                    verifiedIssued, verifiedIssued);
                return MutationResult.Applied;
            });
        }

        public SupplyLotRecord FindLot(DeploymentKey key, string lotId)
        {
            if (!ValidKey(key) || !ValidId(lotId)) throw new ArgumentException("Valid save, mission and lot IDs are required.");
            var rows = store.Query(@"SELECT provenance,issued,linked,examined,reclaimed,extracted,lost,unresolved
                FROM supply_lot WHERE lineage=? AND mission=? AND lot=?", row =>
                {
                    var quantities = new int[BucketColumns.Length];
                    for (int i = 0; i < quantities.Length; i++) quantities[i] = checked((int)row.GetInt64(i+2));
                    return new SupplyLotRecord(row.GetString(0), checked((int)row.GetInt64(1)), quantities);
                }, key.SaveLineageId, key.NativeMissionId, lotId);
            return rows.Count == 0 ? null : rows[0];
        }

        public MutationResult RecordMove(DeploymentKey key, string lotId, string receiptId, SupplyBucket from,
            SupplyBucket to, int quantity)
        {
            if (!ValidKey(key) || !ValidId(lotId) || !ValidId(receiptId)) return MutationResult.Rejected;
            return store.Transaction(() =>
            {
                var previous = store.Query(@"SELECT source,destination,quantity FROM supply_move
                    WHERE lineage=? AND mission=? AND lot=? AND receipt=?", row =>
                    row.GetInt64(0) == (int)from && row.GetInt64(1) == (int)to && row.GetInt64(2) == quantity,
                    key.SaveLineageId, key.NativeMissionId, lotId, receiptId);
                if (previous.Count != 0) return previous[0] ? MutationResult.Duplicate : MutationResult.Conflict;
                if (quantity <= 0 || !SupplyLot.CanMove(from, to)) return MutationResult.Rejected;
                // Only the enum-selected, fixed column names enter this statement.
                string debit = BucketColumns[(int)from], credit = BucketColumns[(int)to];
                int changed = store.Execute("UPDATE supply_lot SET " + debit + "=" + debit + "-?, " + credit + "=" +
                    credit + "+? WHERE lineage=? AND mission=? AND lot=? AND " + debit + ">=?",
                    quantity, quantity, key.SaveLineageId, key.NativeMissionId, lotId, quantity);
                if (changed == 0) return MutationResult.Rejected;
                store.Execute(@"INSERT INTO supply_move(lineage,mission,lot,receipt,source,destination,quantity)
                    VALUES(?,?,?,?,?,?,?)", key.SaveLineageId, key.NativeMissionId, lotId, receiptId,
                    (int)from, (int)to, quantity);
                return MutationResult.Applied;
            });
        }

        public void Dispose() => store.Dispose();
    }
}
