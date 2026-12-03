using System;
using System.Linq;

namespace DisposablePersonnel.Persistence
{
    // One consumer per destination file. Source records are immutable. Only the
    // destination transaction writes, so recovery needs no cross-file commit.
    internal static class OperationProjection
    {
        internal static void Initialize(SqliteStore destination)
        {
            destination.Execute(@"CREATE TABLE IF NOT EXISTS dp_projection_cursor (
                origin_id TEXT NOT NULL PRIMARY KEY, sequence INTEGER NOT NULL, event_id TEXT NOT NULL)");
        }

        internal static int Apply(SqliteStore destination, string channelId, string profileId,
            OperationsDatabase source, int limit, Action<OperationChange> consume)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (channelId != source.ChannelId || profileId != source.ProfileId)
                throw new ArgumentException("Operations database scope mismatch.", nameof(source));
            if (limit < 1 || limit > OperationsDatabase.MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(limit));

            return destination.Transaction(() =>
            {
                var previous = destination.Query("SELECT sequence, event_id FROM dp_projection_cursor WHERE origin_id=?",
                    row => new { Sequence = row.GetInt64(0), EventId = row.GetString(1) }, source.DatabaseId).SingleOrDefault();
                long after = 0;
                if (previous != null)
                {
                    if (source.HasChange(previous.Sequence, previous.EventId))
                        after = previous.Sequence;
                    else
                        destination.Execute("DELETE FROM dp_projection_cursor WHERE origin_id=?", source.DatabaseId);
                }

                var changes = source.ReadChanges(after, limit);
                foreach (var change in changes) consume(change);
                if (changes.Count > 0)
                {
                    var last = changes[changes.Count - 1];
                    destination.Execute(@"INSERT OR REPLACE INTO dp_projection_cursor(origin_id,sequence,event_id)
                        VALUES (?,?,?)", source.DatabaseId, last.Sequence, last.EventId);
                }
                return changes.Count;
            });
        }
    }
}
