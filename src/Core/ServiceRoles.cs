using System;
using System.Collections.Generic;

namespace DisposablePersonnel.Core
{
    public enum PersonnelSource { Twitch, Offline }
    public enum ServiceBranch { Crew, Clone, Bot }

    // Mod-owned identifiers from a native adapter's allowlist, not viewer object IDs.
    public sealed class ServiceRole
    {
        public const string CrewId = "crew";
        public string Id { get; }
        public string DisplayName { get; }
        public ServiceBranch Branch { get; }
        public bool Available { get; }
        public bool DeckSupported { get; }
        public bool TacticalSupported { get; }

        public ServiceRole(string id, string displayName, ServiceBranch branch,
            bool available, bool deckSupported, bool tacticalSupported)
        {
            Id = Guard.Id(id, nameof(id));
            DisplayName = Guard.Id(displayName, nameof(displayName));
            if (!Enum.IsDefined(typeof(ServiceBranch), branch)) throw new ArgumentOutOfRangeException(nameof(branch));
            if ((branch == ServiceBranch.Crew) != StringComparer.Ordinal.Equals(id, CrewId))
                throw new ArgumentException("Ordinary crew requires canonical crew ID.");
            if (branch == ServiceBranch.Crew && (!available || !deckSupported || tacticalSupported))
                throw new ArgumentException("Ordinary crew is noncombat.");
            if (available && !deckSupported && !tacticalSupported)
                throw new ArgumentException("Available role needs a supported representation.");
            Branch = branch; Available = available; DeckSupported = deckSupported; TacticalSupported = tacticalSupported;
        }
    }

    public sealed class ServiceRoleCatalog
    {
        private readonly Dictionary<string, ServiceRole> byId = new Dictionary<string, ServiceRole>(StringComparer.Ordinal);
        public IReadOnlyList<ServiceRole> Roles { get; }
        public ServiceRoleCatalog(IEnumerable<ServiceRole> definitions)
        {
            if (definitions == null) throw new ArgumentNullException(nameof(definitions));
            var list = new List<ServiceRole>();
            foreach (var role in definitions)
            {
                if (role == null || byId.ContainsKey(role.Id)) throw new ArgumentException("Missing or duplicate role.");
                byId.Add(role.Id, role);
                list.Add(role);
            }
            if (!byId.ContainsKey(ServiceRole.CrewId)) throw new ArgumentException("Crew role required.");
            list.Sort((a,b) => StringComparer.Ordinal.Compare(a.Id,b.Id));
            Roles = list.AsReadOnly();
        }

        public ServiceRole Find(string id)
        {
            ServiceRole role;
            return id != null && byId.TryGetValue(id, out role) ? role : null;
        }

        // Equal available branch weight, then equal type weight within the branch.
        public ServiceRole DrawInitial(Random random, bool allowCombatRoles)
        {
            if (random == null) throw new ArgumentNullException(nameof(random));
            if (!allowCombatRoles) return byId[ServiceRole.CrewId];
            var branches = new List<ServiceBranch>();
            var choices = new Dictionary<ServiceBranch, List<ServiceRole>>();
            foreach (var role in Roles)
            {
                if (!role.Available) continue;
                List<ServiceRole> list;
                if (!choices.TryGetValue(role.Branch, out list))
                {
                    list = new List<ServiceRole>();
                    choices.Add(role.Branch, list);
                    branches.Add(role.Branch);
                }
                list.Add(role);
            }
            var branch = choices[branches[random.Next(branches.Count)]];
            return branch[random.Next(branch.Count)];
        }

        // Preference filter only. Actual entity, unlocks, stock and native state require adapter proof.
        public bool CanBindTactical(PersonnelEntry person, string actualRoleId, ServiceBranch branch)
        {
            if (person == null || !person.Eligible || !person.TacticalAllowed ||
                (branch != ServiceBranch.Clone && branch != ServiceBranch.Bot) ||
                !StringComparer.Ordinal.Equals(person.ServiceRoleId, actualRoleId)) return false;
            var role = Find(actualRoleId);
            return role != null && role.Available && role.TacticalSupported && role.Branch == branch;
        }

        public ServiceRole DeckRepresentation(PersonnelEntry person)
        {
            if (person == null || !person.Eligible) return null;
            var role = Find(person.ServiceRoleId);
            // Visual fallback only; never rewrite preference or substitute tactical type.
            return role != null && role.Available && role.DeckSupported ? role : byId[ServiceRole.CrewId];
        }
    }

    public sealed class RolePreference
    {
        public string RoleId { get; }
        public long Revision { get; }
        internal RolePreference(string roleId, long revision) { RoleId = roleId; Revision = revision; }
    }

    // Single-owner in-memory reference model. No provider debit or durable transaction.
    public sealed class ServicePreferences
    {
        private sealed class Transfer
        {
            internal readonly string Viewer, Target;
            internal readonly long Revision;
            internal readonly int Credits;
            internal Transfer(string viewer, string target, long revision, int credits)
            { Viewer = viewer; Target = target; Revision = revision; Credits = credits; }
        }
        private readonly Dictionary<string, RolePreference> choices = new Dictionary<string, RolePreference>(StringComparer.Ordinal);
        private readonly Dictionary<string, Transfer> receipts = new Dictionary<string, Transfer>(StringComparer.Ordinal);
        public string ChannelId { get; }
        public ServicePreferences(string channelId) { ChannelId = Guard.Id(channelId, nameof(channelId)); }
        private bool Scoped(PersonnelEntry person) => person != null && StringComparer.Ordinal.Equals(person.ChannelId, ChannelId);

        public RolePreference Find(string viewerId)
        {
            Guard.Id(viewerId, nameof(viewerId));
            RolePreference value;
            return choices.TryGetValue(viewerId, out value) ? value : null;
        }

        public PersonnelEntry Enlist(PersonnelEntry person, ServiceRoleCatalog catalog, Random random)
        {
            if (!Scoped(person) || !person.Eligible) throw new ArgumentException("Ineligible or foreign personnel.");
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (random == null) throw new ArgumentNullException(nameof(random));
            var value = Find(person.ViewerId);
            if (value == null)
            {
                value = new RolePreference(catalog.DrawInitial(random, person.TacticalAllowed).Id, 1);
                choices.Add(person.ViewerId, value);
            }
            return person.WithServiceRole(value.RoleId);
        }

        private void Set(string viewerId, string roleId)
        {
            var old = Find(viewerId);
            choices[viewerId] = new RolePreference(roleId, old == null ? 1 : checked(old.Revision + 1));
        }

        // Free safety exit. Advance revision even if already crew, invalidating pending quotes.
        public MutationResult ChooseCrew(PersonnelEntry person)
        {
            if (!Scoped(person)) return MutationResult.Rejected;
            Set(person.ViewerId, ServiceRole.CrewId);
            return MutationResult.Applied;
        }

        public MutationResult SetOfflineRole(PersonnelEntry person, ServiceRoleCatalog catalog, string roleId)
        {
            if (!Scoped(person) || !person.Eligible || person.Source != PersonnelSource.Offline || catalog == null)
                return MutationResult.Rejected;
            var target = catalog.Find(roleId);
            if (target == null || !target.Available || (target.Branch != ServiceBranch.Crew && !person.TacticalAllowed))
                return MutationResult.Rejected;
            var old = Find(person.ViewerId);
            if (old != null && old.RoleId == roleId) return MutationResult.Duplicate;
            Set(person.ViewerId, roleId);
            return MutationResult.Applied;
        }

        public bool CanRequestTransfer(PersonnelEntry person, ServiceRoleCatalog catalog, long expectedRevision, string requestedRoleId)
        {
            if (!Scoped(person) || !person.Eligible || !person.TacticalAllowed ||
                person.Source != PersonnelSource.Twitch || catalog == null || requestedRoleId == ServiceRole.CrewId)
                return false;
            var old = Find(person.ViewerId);
            var target = catalog.Find(requestedRoleId);
            return old != null && old.Revision == expectedRevision && old.RoleId != requestedRoleId &&
                target != null && target.Available;
        }

        // Only after verified provider receipt and exact quoted debit. The production
        // coordinator reserves intent, atomically persists and reconciles ambiguous settlement.
        public MutationResult RecordVerifiedTransfer(PersonnelEntry person, ServiceRoleCatalog catalog,
            string provider, string providerReceiptId, long expectedRevision, string requestedRoleId, int verifiedCredits)
        {
            Guard.Id(provider, nameof(provider));
            Guard.Id(providerReceiptId, nameof(providerReceiptId));
            if (!Scoped(person) || person.Source != PersonnelSource.Twitch) return MutationResult.Rejected;
            string key = provider.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + provider + providerReceiptId;
            Transfer old;
            if (receipts.TryGetValue(key, out old))
                return old.Viewer == person.ViewerId && old.Target == requestedRoleId &&
                    old.Revision == expectedRevision && old.Credits == verifiedCredits ? MutationResult.Duplicate : MutationResult.Conflict;
            if (verifiedCredits <= 0 || !CanRequestTransfer(person,catalog,expectedRevision,requestedRoleId))
                return MutationResult.Rejected;
            Set(person.ViewerId, requestedRoleId);
            receipts.Add(key,new Transfer(person.ViewerId,requestedRoleId,expectedRevision,verifiedCredits));
            return MutationResult.Applied;
        }
    }
}
