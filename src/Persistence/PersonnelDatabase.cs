using System;
using System.Collections.Generic;
using System.IO;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public sealed partial class PersonnelJournal
    {
        private readonly SqliteStore database;

        private PersonnelJournal(SqliteStore store, FileStream ownership, string channelId, string profileId)
            : this(ownership, channelId, profileId)
        {
            database = store;
        }

        // One journal owner maintains the in-memory roster and its selection gates.
        // Other SQLite connections may read personnel or maintain unrelated tables.
        public static PersonnelJournal OpenDatabase(string databasePath, string channelId, string profileId,
            string legacyJournalPath = null)
        {
            if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Personnel database path required.");
            if (!ValidField(channelId,128) || !ValidField(profileId,128)) throw new ArgumentException("Registry scope required.");
            string path = Path.GetFullPath(databasePath);
            if (legacyJournalPath != null)
            {
                legacyJournalPath = Path.GetFullPath(legacyJournalPath);
                var comparison = Path.DirectorySeparatorChar=='\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(path,legacyJournalPath,comparison))
                    throw new ArgumentException("Legacy journal and personnel database paths must be different.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            // The permanent empty sidecar avoids unlink/recreate races. A crashed
            // process releases its OS file lock without any stale-lock recovery.
            var owner = new FileStream(path + ".owner", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            SqliteStore store = null;
            try
            {
                store = new SqliteStore(path);
                var journal = new PersonnelJournal(store, owner, channelId, profileId);
                store.Transaction(() =>
                {
                    store.RequireKind("personnel",channelId,profileId);
                    journal.InitializeDatabase(legacyJournalPath);
                });
                // Scope and schema were verified before changing journal mode.
                // WAL permits concurrent HR reads and avoids rewriting the rollback
                // journal on every bounded registration batch. Keep full durability.
                var mode = (string)store.Scalar("PRAGMA journal_mode=WAL");
                if (!string.Equals(mode,"wal",StringComparison.OrdinalIgnoreCase) &&
                    mode != "delete" && mode != "truncate" && mode != "persist")
                    throw new IOException("No supported durable personnel journal mode.");
                store.Execute("PRAGMA synchronous=FULL");
                if (!Equals(store.Scalar("PRAGMA synchronous"),2L))
                    throw new IOException("Personnel commit durability unavailable.");
                return journal;
            }
            catch
            {
                try { store?.Dispose(); }
                finally { owner.Dispose(); }
                throw;
            }
        }

        internal static long ReadCommittedRoster(SqliteStore store, string channelId,
            Dictionary<string,PersonnelEntry> rows, Dictionary<string,long> revisions,
            Dictionary<string,ParticipationMode> restrictions)
        {
            if (RegistryTableCount(store) != 4) throw new InvalidDataException("Personnel registry schema is incomplete.");
            long committedRevision = ReadRegistryRevision(store);
            LoadRoster(store, channelId, rows, revisions, restrictions);
            return committedRevision;
        }

        private static long RegistryTableCount(SqliteStore store) => (long)store.Scalar(@"SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name IN ('dp_registry','dp_personnel','dp_restrictions','dp_preference_receipts')");

        private static long ReadRegistryRevision(SqliteStore store)
        {
            var stored = store.Scalar(@"SELECT revision FROM dp_registry WHERE singleton=1 AND schema_version=1
                AND (SELECT COUNT(*) FROM dp_registry)=1");
            if (!(stored is long committedRevision) || committedRevision < 0)
                throw new InvalidDataException("Unsupported or incomplete personnel registry.");
            return committedRevision;
        }

        private void InitializeDatabase(string legacyPath)
        {
            long tableCount = RegistryTableCount(database);
            if (tableCount == 0)
            {
                CreateRegistryTables();
                database.Execute("INSERT INTO dp_registry VALUES(1,1,0,0,0)");
            }
            else if (tableCount != 4) throw new InvalidDataException("Personnel registry schema is incomplete.");
            revision = ReadRegistryRevision(database);
            RecoveredTailBytes = (long)database.Scalar("SELECT recovered_legacy_tail FROM dp_registry WHERE singleton=1");
            if (legacyPath != null &&
                (long)database.Scalar("SELECT imported_legacy FROM dp_registry WHERE singleton=1") == 0 &&
                ImportLegacy(legacyPath))
            {
                database.Execute("UPDATE dp_registry SET imported_legacy=1,revision=?,recovered_legacy_tail=? WHERE singleton=1",
                    revision,RecoveredTailBytes);
                return;
            }
            LoadRoster(database, ChannelId, rows, preferenceRevisions, unregisteredRestrictions);
            LoadPages(database, "dp_preference_receipts", "operation_id",
                @"operation_id,viewer_id,expected_revision,action,role_id,provider,provider_receipt_id,quoted_credits,verified_credits", row =>
            {
                var command = new PreferenceCommand(ChannelId,ProfileId,row.GetString(1),row.GetString(0),row.GetInt64(2),
                    (PreferenceAction)checked((int)row.GetInt64(3)),row.IsNull(4)?null:row.GetString(4),
                    row.IsNull(5)?null:row.GetString(5),row.IsNull(6)?null:row.GetString(6),
                    checked((int)row.GetInt64(7)),checked((int)row.GetInt64(8)));
                if (!ValidPreference(command)) throw new InvalidDataException("Invalid stored preference receipt.");
                preferenceReceipts.Add(command.OperationId,command);
                if (command.Action==PreferenceAction.VerifiedTransfer) transferReceipts.Add(TransferKey(command),command);
            });
        }

        private static void LoadRoster(SqliteStore store, string channelId, Dictionary<string,PersonnelEntry> rows,
            Dictionary<string,long> revisions, Dictionary<string,ParticipationMode> restrictions)
        {
            LoadPages(store, "dp_personnel", "viewer_id", "viewer_id,alias,role_id,source,eligible,tactical,preference_revision", row =>
            {
                string id = row.GetString(0);
                string alias = row.GetString(1);
                string role = row.GetString(2);
                long source = row.GetInt64(3);
                long eligible = row.GetInt64(4);
                long tactical = row.GetInt64(5);
                long version = row.GetInt64(6);
                if (!ValidField(id,128) || !ValidField(alias,OfflineNames.MaximumAliasLength) || !ValidField(role,128) ||
                    source < 0 || source > 1 || eligible < 0 || eligible > 1 || tactical < 0 || tactical > 1 ||
                    version < 1 || id.StartsWith(OfflineNames.IdPrefix, StringComparison.OrdinalIgnoreCase) !=
                    (source == (int)PersonnelSource.Offline))
                    throw new InvalidDataException("Invalid stored personnel entry.");
                rows.Add(id,new PersonnelEntry(channelId,id,alias,eligible!=0,role,(PersonnelSource)source,tactical!=0));
                if (version!=1) revisions.Add(id,version);
            });
            LoadPages(store, "dp_restrictions", "viewer_id", "viewer_id,mode,preference_revision", row =>
            {
                string id = row.GetString(0);
                long mode = row.GetInt64(1);
                long version = row.GetInt64(2);
                if (rows.ContainsKey(id)) throw new InvalidDataException("Conflicting personnel restriction.");
                if (!ValidField(id,128) || id.StartsWith(OfflineNames.IdPrefix, StringComparison.OrdinalIgnoreCase) ||
                    (mode != (int)ParticipationMode.CrewOnly && mode != (int)ParticipationMode.Retired) || version < 1)
                    throw new InvalidDataException("Invalid stored personnel restriction.");
                restrictions.Add(id,(ParticipationMode)mode);
                revisions.Add(id,version);
            });
        }

        private void CreateRegistryTables()
        {
            database.Execute(@"CREATE TABLE dp_registry(
                singleton INTEGER PRIMARY KEY CHECK(singleton=1), schema_version INTEGER NOT NULL, revision INTEGER NOT NULL CHECK(revision>=0),
                recovered_legacy_tail INTEGER NOT NULL CHECK(recovered_legacy_tail>=0),
                imported_legacy INTEGER NOT NULL CHECK(imported_legacy IN (0,1)))");
            database.Execute(@"CREATE TABLE dp_personnel(
                viewer_id TEXT NOT NULL PRIMARY KEY, alias TEXT NOT NULL, role_id TEXT NOT NULL,
                source INTEGER NOT NULL CHECK(source IN (0,1)), eligible INTEGER NOT NULL CHECK(eligible IN (0,1)),
                tactical INTEGER NOT NULL CHECK(tactical IN (0,1)), preference_revision INTEGER NOT NULL CHECK(preference_revision>=1)
            ) WITHOUT ROWID");
            database.Execute(@"CREATE TABLE dp_restrictions(
                viewer_id TEXT NOT NULL PRIMARY KEY, mode INTEGER NOT NULL CHECK(mode IN (1,2)),
                preference_revision INTEGER NOT NULL CHECK(preference_revision>=1)) WITHOUT ROWID");
            database.Execute(@"CREATE TABLE dp_preference_receipts(
                operation_id TEXT NOT NULL PRIMARY KEY, viewer_id TEXT NOT NULL, expected_revision INTEGER NOT NULL,
                action INTEGER NOT NULL, role_id TEXT, provider TEXT, provider_receipt_id TEXT,
                quoted_credits INTEGER NOT NULL, verified_credits INTEGER NOT NULL,
                UNIQUE(provider,provider_receipt_id)) WITHOUT ROWID");
        }

        private static void LoadPages(SqliteStore store, string table, string key, string columns, Action<SqliteRow> accept)
        {
            const int pageSize = 256;
            string select = "SELECT " + columns + " FROM " + table;
            string pageSuffix = " ORDER BY " + key + " LIMIT ?";
            string firstPage = select + pageSuffix;
            string nextPage = select + " WHERE " + key + ">?" + pageSuffix;
            string ReadRow(SqliteRow row)
            {
                accept(row);
                return row.GetString(0);
            }
            string after = null;
            while (true)
            {
                var page = after == null ? store.Query(firstPage, ReadRow, pageSize) : store.Query(nextPage, ReadRow, after, pageSize);
                if (page.Count < pageSize) return;
                after = page[page.Count-1];
            }
        }

        private bool ImportLegacy(string path)
        {
            FileStream source;
            try { source = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            using (source)
            {
                if (source.Length==0) return false;
                if (revision!=0)
                {
                    byte[] header = Header();
                    if (source.Length != header.Length)
                        throw new InvalidDataException("Both the personnel database and an unimported legacy journal contain records.");
                    using (var reader = new BinaryReader(source,Utf8,true))
                        if (!EqualBytes(header,Exact(reader,header.Length)))
                            throw new InvalidDataException("Legacy journal format or scope mismatch.");
                    return false; // An unused legacy profile has only its header.
                }
                Replay(source,false);
                if (revision==0 && RecoveredTailBytes==0) return false;
            }
            // Replay verifies every complete checksum, scope, receipt and preference
            // transition. Commit all materialized rows and the revision together.
            foreach (var person in rows.Values) InsertPerson(person,PreferenceRevision(person.ViewerId));
            foreach (var restriction in unregisteredRestrictions)
                WriteRestriction(restriction.Key,restriction.Value,PreferenceRevision(restriction.Key));
            foreach (var receipt in preferenceReceipts.Values) WriteReceipt(receipt);
            return true;
        }

        private void CommitDatabase(Action write)
        {
            try
            {
                database.Transaction(() =>
                {
                    int updated = database.Execute("UPDATE dp_registry SET revision=? WHERE singleton=1 AND revision=?",
                        checked(revision+1),revision);
                    if (updated!=1) throw new IOException("Personnel registry revision changed. Reopen the registry.");
                    write();
                });
            }
            catch
            {
                faulted=true;
                throw;
            }
        }

        private void WritePerson(PersonnelEntry person,long version)
        {
            if (unregisteredRestrictions.ContainsKey(person.ViewerId))
                database.Execute("DELETE FROM dp_restrictions WHERE viewer_id=?",person.ViewerId);
            if (!rows.ContainsKey(person.ViewerId)) InsertPerson(person,version);
            else if (database.Execute(@"UPDATE dp_personnel SET alias=?,role_id=?,source=?,eligible=?,tactical=?,preference_revision=?
                WHERE viewer_id=?",person.Alias,person.ServiceRoleId,(int)person.Source,person.Eligible,person.TacticalAllowed,
                version,person.ViewerId)!=1) throw new InvalidDataException("Stored personnel entry missing.");
        }

        private void InsertPerson(PersonnelEntry person,long version)
        {
            database.Execute(@"INSERT INTO dp_personnel
                (viewer_id,alias,role_id,source,eligible,tactical,preference_revision) VALUES(?,?,?,?,?,?,?)",
                person.ViewerId,person.Alias,person.ServiceRoleId,(int)person.Source,person.Eligible,person.TacticalAllowed,version);
        }

        private void WriteRestriction(string viewerId,ParticipationMode mode,long version)
        {
            database.Execute("INSERT OR REPLACE INTO dp_restrictions(viewer_id,mode,preference_revision) VALUES(?,?,?)",
                viewerId,(int)mode,version);
        }

        private void WriteReceipt(PreferenceCommand command)
        {
            database.Execute(@"INSERT INTO dp_preference_receipts
                (operation_id,viewer_id,expected_revision,action,role_id,provider,provider_receipt_id,quoted_credits,verified_credits)
                VALUES(?,?,?,?,?,?,?,?,?)",command.OperationId,command.ViewerId,command.ExpectedRevision,(int)command.Action,
                command.RoleId,command.Provider,command.ProviderReceiptId,command.QuotedCredits,command.VerifiedCredits);
        }
    }
}
