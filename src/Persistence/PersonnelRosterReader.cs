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
            var people = new List<PersonnelEntry>();
            var revisions = new Dictionary<string,long>(StringComparer.Ordinal);
            var restrictions = new Dictionary<string,ParticipationMode>(StringComparer.Ordinal);
            PersonnelReadIndex Empty() => new PersonnelReadIndex(files.ChannelId, files.ProfileId, 0, people, roles, revisions, restrictions);
            // An absent file is not an error and must not create a database.
            try { File.GetAttributes(files.PersonnelPath); }
            catch (FileNotFoundException) { return Empty(); }
            catch (DirectoryNotFoundException) { return Empty(); }
            using (var store = new SqliteStore(files.PersonnelPath, readOnly: true))
            {
                long revision = store.Transaction(() =>
                {
                    store.RequireKind("personnel", files.ChannelId, files.ProfileId);
                    var value = store.Scalar("SELECT revision FROM dp_registry WHERE singleton=1 AND schema_version=1");
                    if (value == null) throw new InvalidDataException("Unsupported registry schema.");
                    long rev = (long)value;
                    string after = "";
                    while (true)
                    {
                        var page = store.Query(@"SELECT viewer_id,alias,role_id,source,eligible,tactical,preference_revision
                            FROM dp_personnel WHERE viewer_id>? ORDER BY viewer_id LIMIT 256", row =>
                        {
                            var id = row.GetString(0);
                            var person = new PersonnelEntry(files.ChannelId,id,row.GetString(1),row.GetInt64(4)!=0,row.GetString(2),
                                (PersonnelSource)checked((int)row.GetInt64(3)),row.GetInt64(5)!=0);
                            revisions.Add(id,row.GetInt64(6));
                            people.Add(person);
                            return id;
                        },after);
                        if (page.Count < 256) break;
                        after=page[page.Count-1];
                    }
                    after="";
                    while (true)
                    {
                        var page = store.Query(@"SELECT viewer_id,mode,preference_revision FROM dp_restrictions
                            WHERE viewer_id>? ORDER BY viewer_id LIMIT 256", row =>
                        {
                            string id=row.GetString(0);
                            var mode=(ParticipationMode)checked((int)row.GetInt64(1));
                            if (mode!=ParticipationMode.CrewOnly && mode!=ParticipationMode.Retired)
                                throw new InvalidDataException("Invalid participation restriction.");
                            restrictions.Add(id,mode);
                            revisions.Add(id,row.GetInt64(2));
                            return id;
                        },after);
                        if (page.Count < 256) break;
                        after=page[page.Count-1];
                    }
                    return rev;
                });
                // Release the SQL transaction before sorting the immutable read index.
                return new PersonnelReadIndex(files.ChannelId, files.ProfileId, revision, people, roles, revisions, restrictions);
            }
        }
    }
}
