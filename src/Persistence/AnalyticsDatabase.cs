using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public sealed class MissionSessionSummary
    {
        public long Completed { get; }
        public long Extracted { get; }
        public long Casualties { get; }
        public long Abandoned { get; }
        public long Other { get; }
        public long MissionsWithKnownKills { get; }
        public long? KnownKills { get; }
        public long MissionsWithKnownTurns { get; }
        public int? LongestKnownTurns { get; }

        internal MissionSessionSummary(SqliteRow row)
        {
            Completed = row.GetInt64(0);
            Extracted = row.GetInt64(1);
            Casualties = row.GetInt64(2);
            Abandoned = row.GetInt64(3);
            Other = row.GetInt64(4);
            MissionsWithKnownKills = row.GetInt64(5);
            KnownKills = MissionsWithKnownKills == 0 ? (long?)null : row.GetInt64(6);
            MissionsWithKnownTurns = row.GetInt64(7);
            LongestKnownTurns = row.IsNull(8) ? (int?)null : checked((int)row.GetInt64(8));
        }
    }

    // This file keeps per-session counts and opaque deduplication receipts.
    // The input represents verified operative outcomes, never inferred viewer activity.
    public sealed class AnalyticsDatabase : IDisposable
    {
        private readonly SqliteStore store;
        private readonly byte[] receiptSalt;
        public string ChannelId { get; }
        public string ProfileId { get; }

        public AnalyticsDatabase(string path, string channelId, string profileId)
        {
            store = new SqliteStore(path);
            try
            {
                ChannelId = channelId;
                ProfileId = profileId;
                string origin = store.RequireKind("analytics", channelId, profileId);
                receiptSalt = Encoding.UTF8.GetBytes(origin);
                store.Transaction(() =>
                {
                    long version = (long)store.Scalar("PRAGMA user_version");
                    if (version == 1) return;
                    if (version != 0) throw new System.IO.InvalidDataException("Unsupported database schema version.");
                    store.Execute(@"CREATE TABLE IF NOT EXISTS analytics_receipt (
                        mission_hash TEXT PRIMARY KEY NOT NULL, result_hash TEXT NOT NULL)");
                    store.Execute(@"CREATE TABLE IF NOT EXISTS mission_session (
                        session TEXT PRIMARY KEY NOT NULL, completed INTEGER NOT NULL DEFAULT 0,
                        extracted INTEGER NOT NULL DEFAULT 0, casualties INTEGER NOT NULL DEFAULT 0,
                        abandoned INTEGER NOT NULL DEFAULT 0, other INTEGER NOT NULL DEFAULT 0,
                        measured_kills INTEGER NOT NULL DEFAULT 0, known_kills INTEGER NOT NULL DEFAULT 0,
                        measured_turns INTEGER NOT NULL DEFAULT 0, longest_turns INTEGER)");
                    store.Execute("PRAGMA user_version=1");
                });
                OperationProjection.Initialize(store);
            }
            catch { store.Dispose(); throw; }
        }

        private string Hash(Action<BinaryWriter> write)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            using (var hash = new HMACSHA256(receiptSalt))
            {
                write(writer);
                writer.Flush();
                buffer.Position = 0;
                return Convert.ToBase64String(hash.ComputeHash(buffer));
            }
        }

        private void ApplyChange(OperationChange change)
        {
            if (change.Kind == OperationChangeKind.Assigned) return;
            var deployment = change.Deployment;
            // A verified offline mission still belongs in an operative's career. It
            // has no measured stream session to contribute to this dashboard.
            if (deployment.SessionId == null) return;
            var result = deployment.Result;
            string mission = Hash(writer =>
            {
                writer.Write("mission");
                writer.Write(deployment.Key.SaveLineageId);
                writer.Write(deployment.Key.NativeMissionId);
            });
            string signature = Hash(writer =>
            {
                writer.Write("result");
                writer.Write(deployment.SessionId);
                writer.Write((int)result.Outcome);
                writer.Write(result.ConfirmedKills ?? -1);
                writer.Write(result.SurvivalTurns ?? -1);
            });
            var previous = (string)store.Scalar("SELECT result_hash FROM analytics_receipt WHERE mission_hash=?", mission);
            if (previous != null)
            {
                if (previous != signature) throw new InvalidDataException("Conflicting verified mission outcome.");
                return;
            }
            store.Execute("INSERT INTO analytics_receipt(mission_hash,result_hash) VALUES(?,?)", mission, signature);
            store.Execute("INSERT OR IGNORE INTO mission_session(session) VALUES(?)", deployment.SessionId);
            store.Execute(@"UPDATE mission_session SET completed=completed+1, extracted=extracted+?,
                casualties=casualties+?, abandoned=abandoned+?, other=other+?,
                measured_kills=measured_kills+?, known_kills=known_kills+?, measured_turns=measured_turns+?,
                longest_turns=CASE WHEN longest_turns IS NULL OR longest_turns<? THEN ? ELSE longest_turns END
                WHERE session=?",
                result.Outcome == MissionOutcome.Extracted, result.Outcome == MissionOutcome.Died,
                result.Outcome == MissionOutcome.Abandoned, result.Outcome == MissionOutcome.Other,
                result.ConfirmedKills.HasValue, result.ConfirmedKills ?? 0, result.SurvivalTurns.HasValue,
                result.SurvivalTurns, result.SurvivalTurns, deployment.SessionId);
        }

        public int Project(OperationsDatabase source, int limit = 64) =>
            OperationProjection.Apply(store, ChannelId, ProfileId, source, limit, ApplyChange);

        // Null means the session has no verified observations in this database.
        public MissionSessionSummary ReadSession(string sessionId)
        {
            if (!OperationsDatabase.ValidId(sessionId)) throw new ArgumentException("Session ID required.", nameof(sessionId));
            var rows = store.Query(@"SELECT completed,extracted,casualties,abandoned,other,measured_kills,
                known_kills,measured_turns,longest_turns FROM mission_session WHERE session=?",
                row => new MissionSessionSummary(row), sessionId);
            return rows.Count == 0 ? null : rows[0];
        }

        public void Dispose() => store.Dispose();
    }
}
