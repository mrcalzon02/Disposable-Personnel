using System;
using System.Collections.Generic;
using System.IO;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    // Background-only committed roster reader. No writer ownership, migration,
    // creation or native save access. A read transaction keeps rows/revisions consistent.
    public static class PersonnelRosterReader
    {
        public static PersonnelReadIndex Read(PersonnelDatabaseFiles files, ServiceRoleCatalog roles)
        {
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (roles == null) throw new ArgumentNullException(nameof(roles));
            var people = new Dictionary<string,PersonnelEntry>(StringComparer.Ordinal);
            var revisions = new Dictionary<string,long>(StringComparer.Ordinal);
            var restrictions = new Dictionary<string,ParticipationMode>(StringComparer.Ordinal);
            string path = files.PersonnelPath;
            long revision = 0;
            if (DatabaseFileExists(path))
            {
                using (var store = new SqliteStore(path, readOnly: true))
                {
                    revision = store.Transaction(() =>
                    {
                        store.RequireKind("personnel", files.ChannelId, files.ProfileId);
                        return PersonnelJournal.ReadCommittedRoster(store, files.ChannelId, people, revisions, restrictions);
                    });
                }
            }
            return new PersonnelReadIndex(files.ChannelId, files.ProfileId, revision, people.Values, roles, revisions, restrictions);
        }

        private static bool DatabaseFileExists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }
}
