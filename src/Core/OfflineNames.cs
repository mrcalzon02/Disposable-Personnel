using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;

namespace DisposablePersonnel.Core
{
    public sealed class OfflineImport
    {
        public IReadOnlyList<PersonnelEntry> Entries { get; }
        public IReadOnlyList<int> InvalidLines { get; }
        public int DuplicateCount { get; }
        internal OfflineImport(List<PersonnelEntry> entries, List<int> invalid, int duplicates)
        { Entries = entries.AsReadOnly(); InvalidLines = invalid.AsReadOnly(); DuplicateCount = duplicates; }
    }

    // Pure parser. File I/O, strict UTF-8 decoding, last-valid snapshot and
    // durable retirement of removed names belong in the local persistence adapter.
    public static class OfflineNames
    {
        public const string IdPrefix = "offline:";
        public const int MaximumCharacters = 1048576;
        public const int MaximumLines = 20000;
        public const int MaximumNames = 10000;
        public const int MaximumAliasLength = 64;

        public static OfflineImport Parse(string channelId, string content, bool allowTactical)
        {
            Guard.Id(channelId, nameof(channelId));
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (content.Length > MaximumCharacters) throw new ArgumentException("Name file exceeds size limit.");
            var entries = new List<PersonnelEntry>();
            var invalid = new List<int>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int duplicates = 0, number = 0;
            using (var reader = new StringReader(content))
            using (var sha = SHA256.Create())
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (++number > MaximumLines) throw new ArgumentException("Name file exceeds line limit.");
                    if (number == 1 && line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                    string alias = line.Trim();
                    if (alias.Length == 0 || alias.StartsWith("#", StringComparison.Ordinal)) continue;
                    try { alias = alias.Normalize(NormalizationForm.FormC); }
                    catch (ArgumentException) { invalid.Add(number); continue; }
                    if (!ValidAlias(alias)) { invalid.Add(number); continue; }
                    string canonical = alias.ToUpperInvariant().Normalize(NormalizationForm.FormC);
                    string id = IdPrefix + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
                    if (!seen.Add(id)) { duplicates++; continue; }
                    if (entries.Count >= MaximumNames) throw new ArgumentException("Name file exceeds roster limit.");
                    entries.Add(new PersonnelEntry(channelId, id, alias, true, null, PersonnelSource.Offline, allowTactical));
                }
            }
            return new OfflineImport(entries,invalid,duplicates);
        }

        private static bool ValidAlias(string value)
        {
            if (value.Length == 0 || value.Length > MaximumAliasLength) return false;
            foreach (char c in value)
            {
                var kind = char.GetUnicodeCategory(c);
                if (char.IsControl(c) || kind == UnicodeCategory.Format || kind == UnicodeCategory.LineSeparator ||
                    kind == UnicodeCategory.ParagraphSeparator || c == '<' || c == '>' || c == '[' || c == ']') return false;
            }
            return true;
        }
    }

    public enum RecruitmentSourceMode { LiveOnly, OfflineOnly, AutomaticFallback }

    public static class RecruitmentPool
    {
        // Role filtering comes before fallback. The caller provides authorized,
        // currently eligible live identities; disconnection excludes that source.
        public static RosterSnapshot Select(RosterSnapshot roster, RecruitmentSourceMode mode,
            bool twitchConnected, ServiceRoleCatalog catalog = null, string actualRoleId = null, ServiceBranch? branch = null)
        {
            if (roster == null) throw new ArgumentNullException(nameof(roster));
            if (!Enum.IsDefined(typeof(RecruitmentSourceMode),mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            if (branch.HasValue != (actualRoleId != null) || (branch.HasValue && catalog == null))
                throw new ArgumentException("Tactical selection requires catalog, role and branch.");
            var live = new List<PersonnelEntry>();
            var offline = new List<PersonnelEntry>();
            foreach (var person in roster.Entries)
            {
                if (!person.Eligible) continue;
                if (branch.HasValue && !catalog.CanBindTactical(person,actualRoleId,branch.Value)) continue;
                if (person.Source == PersonnelSource.Offline) offline.Add(person);
                else if (twitchConnected) live.Add(person);
            }
            if (mode == RecruitmentSourceMode.LiveOnly) return new RosterSnapshot(roster.ChannelId,live);
            if (mode == RecruitmentSourceMode.OfflineOnly) return new RosterSnapshot(roster.ChannelId,offline);
            return new RosterSnapshot(roster.ChannelId,live.Count > 0 ? live : offline);
        }
    }
}
