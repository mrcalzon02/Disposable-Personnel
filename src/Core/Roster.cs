using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace DisposablePersonnel.Core
{
    internal static class Guard
    {
        internal static string Id(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Required identity.", name);
            return value;
        }
    }

    // Immutable domain identity. Alias is data, not markup; presentation must encode/filter it.
    public sealed class PersonnelEntry
    {
        public string ChannelId { get; }
        public string ViewerId { get; }
        public string Alias { get; }
        public bool Eligible { get; }
        public string ServiceRoleId { get; }
        public PersonnelSource Source { get; }
        public bool TacticalAllowed { get; }
        public PersonnelEntry(string channelId, string viewerId, string alias, bool eligible,
            string serviceRoleId = null, PersonnelSource source = PersonnelSource.Twitch, bool tacticalAllowed = false)
        {
            ChannelId = Guard.Id(channelId, nameof(channelId));
            ViewerId = Guard.Id(viewerId, nameof(viewerId));
            Alias = Guard.Id(alias, nameof(alias));
            Eligible = eligible;
            if (!Enum.IsDefined(typeof(PersonnelSource), source)) throw new ArgumentOutOfRangeException(nameof(source));
            if (ViewerId.StartsWith(OfflineNames.IdPrefix, StringComparison.OrdinalIgnoreCase) != (source == PersonnelSource.Offline))
                throw new ArgumentException("Offline identities must use reserved namespace.", nameof(viewerId));
            ServiceRoleId = serviceRoleId == null ? null : Guard.Id(serviceRoleId, nameof(serviceRoleId));
            Source = source;
            TacticalAllowed = tacticalAllowed;
        }

        public PersonnelEntry WithServiceRole(string roleId) =>
            new PersonnelEntry(ChannelId, ViewerId, Alias, Eligible, Guard.Id(roleId, nameof(roleId)), Source, TacticalAllowed);
    }

    public enum RosterFilter { All, Eligible, Aboard, Elsewhere }

    public sealed class RosterPage
    {
        public IReadOnlyList<PersonnelEntry> Rows { get; }
        public int TotalMatches { get; }
        public int? NextOffset { get; }
        internal RosterPage(List<PersonnelEntry> rows, int total, int? next)
        {
            Rows = rows.AsReadOnly();
            TotalMatches = total;
            NextOffset = next;
        }
    }

    // Small in-memory reference snapshot. Construct/query on a worker, not every frame.
    // Production storage must supply indexed asynchronous pages and consistent snapshots.
    public sealed class RosterSnapshot
    {
        private readonly ReadOnlyCollection<PersonnelEntry> rows;
        public const int MaximumPageSize = 100;
        public string ChannelId { get; }
        public IReadOnlyList<PersonnelEntry> Entries => rows;
        public RosterSnapshot(string channelId, IEnumerable<PersonnelEntry> entries)
        {
            ChannelId = Guard.Id(channelId, nameof(channelId));
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<PersonnelEntry>();
            foreach (var entry in entries)
            {
                if (entry == null || !StringComparer.Ordinal.Equals(entry.ChannelId, ChannelId))
                    throw new ArgumentException("Cross-channel or missing roster entry.", nameof(entries));
                if (!ids.Add(entry.ViewerId))
                    throw new ArgumentException("Roster snapshot requires unique viewer identities.", nameof(entries));
                list.Add(entry);
            }
            list.Sort((a, b) =>
            {
                int alias = StringComparer.OrdinalIgnoreCase.Compare(a.Alias, b.Alias);
                return alias != 0 ? alias : StringComparer.Ordinal.Compare(a.ViewerId, b.ViewerId);
            });
            rows = list.AsReadOnly();
        }

        public RosterPage Query(string search, RosterFilter filter, int offset, int pageSize, CrewVisit visit = null, string serviceRoleId = null, PersonnelSource? source = null)
        {
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (pageSize < 1 || pageSize > MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(pageSize));
            if (!Enum.IsDefined(typeof(RosterFilter), filter)) throw new ArgumentOutOfRangeException(nameof(filter));
            if (visit != null && !StringComparer.Ordinal.Equals(ChannelId, visit.ChannelId))
                throw new ArgumentException("Cross-channel visit.", nameof(visit));
            var aboard = new HashSet<string>(StringComparer.Ordinal);
            if (visit != null) foreach (var slot in visit.Slots) aboard.Add(slot.Person.ViewerId);
            var result = new List<PersonnelEntry>(pageSize);
            int total = 0;
            foreach (var person in rows)
            {
                if (!string.IsNullOrEmpty(search) && person.Alias.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (serviceRoleId != null && !StringComparer.Ordinal.Equals(person.ServiceRoleId, serviceRoleId)) continue;
                if (source.HasValue && person.Source != source.Value) continue;
                if (filter == RosterFilter.Eligible && !person.Eligible) continue;
                if (filter == RosterFilter.Aboard && !aboard.Contains(person.ViewerId)) continue;
                if (filter == RosterFilter.Elsewhere && aboard.Contains(person.ViewerId)) continue;
                if (total >= offset && result.Count < pageSize) result.Add(person);
                total++;
            }
            int? next = (long)offset + result.Count < total && result.Count > 0 ? (int?) (offset + result.Count) : null;
            return new RosterPage(result, total, next);
        }
    }

    public sealed class CrewSlot
    {
        public int Slot { get; }
        public PersonnelEntry Person { get; }
        internal CrewSlot(int slot, PersonnelEntry person) { Slot = slot; Person = person; }
    }

    // Plan only: native adapter must enforce the physical 50-actor ceiling and release
    // old actor slots before applying a new visit. A visit never creates deployments.
    public sealed class CrewVisit
    {
        public const int HardLimit = 50;
        public string ChannelId { get; }
        public string VisitId { get; }
        public IReadOnlyList<CrewSlot> Slots { get; }
        private CrewVisit(string channelId, string visitId, List<CrewSlot> slots)
        {
            ChannelId = channelId;
            VisitId = Guard.Id(visitId, nameof(visitId));
            Slots = slots.AsReadOnly();
        }

        public static CrewVisit Create(RosterSnapshot roster, string visitId, int budget, Random random)
        {
            if (roster == null) throw new ArgumentNullException(nameof(roster));
            if (random == null) throw new ArgumentNullException(nameof(random));
            if (budget < 0 || budget > HardLimit) throw new ArgumentOutOfRangeException(nameof(budget));
            var selected = new List<PersonnelEntry>(budget);
            int eligibleSeen = 0;
            // Uniform reservoir sampling without replacement over the unique eligible rows.
            if (budget > 0) foreach (var person in roster.Entries)
            {
                if (!person.Eligible) continue;
                eligibleSeen++;
                if (selected.Count < budget) selected.Add(person);
                else
                {
                    int index = random.Next(eligibleSeen);
                    if (index < budget) selected[index] = person;
                }
            }
            // Randomize order independently of sorted input (including small rosters).
            for (int i = selected.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                var tmp = selected[i]; selected[i] = selected[j]; selected[j] = tmp;
            }
            var slots = new List<CrewSlot>(selected.Count);
            for (int i = 0; i < selected.Count; i++) slots.Add(new CrewSlot(i, selected[i]));
            return new CrewVisit(roster.ChannelId, visitId, slots);
        }

        // Remove an invalidated viewer without shifting anyone else's actor binding.
        public CrewVisit Without(string viewerId)
        {
            Guard.Id(viewerId, nameof(viewerId));
            var retained = new List<CrewSlot>(Slots.Count);
            foreach (var slot in Slots)
                if (!StringComparer.Ordinal.Equals(slot.Person.ViewerId, viewerId)) retained.Add(slot);
            return new CrewVisit(ChannelId, VisitId, retained);
        }
    }
}
