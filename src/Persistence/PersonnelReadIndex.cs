using System;
using System.Collections.Generic;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum HrPresenceFilter { All, Aboard, Elsewhere }
    public enum HrEligibilityFilter { All, Eligible, Inactive }

    // The native adapter supplies actual instantiated/represented identities,
    // not the full chat roster or a speculative spawn plan.
    public sealed class HrPresence
    {
        private readonly HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
        public string ChannelId { get; }
        public string ProfileId { get; }
        public string VisitId { get; }
        public int Count => ids.Count;
        public HrPresence(string channelId,string profileId,string visitId,IReadOnlyList<string> viewerIds)
        {
            ChannelId=Require(channelId); ProfileId=Require(profileId); VisitId=Require(visitId);
            if(viewerIds==null || viewerIds.Count>CrewVisit.HardLimit)
                throw new ArgumentException("Invalid presence snapshot.");
            foreach(string id in viewerIds)
                if(!ids.Add(Require(id))) throw new ArgumentException("Duplicate presence identity.");
        }
        private static string Require(string value)
        {
            if(string.IsNullOrWhiteSpace(value) || value.Length>128) throw new ArgumentException("Invalid identity.");
            return value;
        }
        internal bool Contains(string id) => ids.Contains(id);
    }

    // Immutable criteria. Reuse the same instance when moving between pages.
    public sealed class HrCriteria
    {
        public string Search { get; }
        public PersonnelSource? Source { get; }
        public ServiceBranch? Branch { get; }
        public string RoleId { get; }
        public HrEligibilityFilter Eligibility { get; }
        public HrPresenceFilter PresenceFilter { get; }
        public HrPresence Presence { get; }
        public HrCriteria(string search="",PersonnelSource? source=null,ServiceBranch? branch=null,
            string roleId=null,HrEligibilityFilter eligibility=HrEligibilityFilter.All,
            HrPresenceFilter presenceFilter=HrPresenceFilter.All,HrPresence presence=null)
        {
            Search=(search??"").Trim();
            if(Search.Length>OfflineNames.MaximumAliasLength) throw new ArgumentOutOfRangeException(nameof(search));
            if(source.HasValue && !Enum.IsDefined(typeof(PersonnelSource),source.Value)) throw new ArgumentOutOfRangeException(nameof(source));
            if(branch.HasValue && !Enum.IsDefined(typeof(ServiceBranch),branch.Value)) throw new ArgumentOutOfRangeException(nameof(branch));
            if(roleId!=null && (string.IsNullOrWhiteSpace(roleId)||roleId.Length>128)) throw new ArgumentException("Invalid role.");
            if(!Enum.IsDefined(typeof(HrEligibilityFilter),eligibility) ||
                !Enum.IsDefined(typeof(HrPresenceFilter),presenceFilter)) throw new ArgumentOutOfRangeException();
            if(presenceFilter!=HrPresenceFilter.All && presence==null)
                throw new ArgumentException("Presence filter needs a verified visit snapshot.");
            Source=source; Branch=branch; RoleId=roleId; Eligibility=eligibility;
            PresenceFilter=presenceFilter; Presence=presence;
        }
    }

    public sealed class HrRow
    {
        public PersonnelEntry Person { get; }
        public ServiceBranch? Branch { get; }
        public bool? Aboard { get; }
        public long PreferenceRevision { get; }
        internal HrRow(PersonnelEntry person,ServiceBranch? branch,bool? aboard,long preferenceRevision)
        { Person=person; Branch=branch; Aboard=aboard; PreferenceRevision=preferenceRevision; }
    }

    public sealed class HrPage
    {
        public IReadOnlyList<HrRow> Rows { get; }
        public int TotalRegistered { get; }
        public int TotalMatches { get; }
        public int Offset { get; }
        public int? NextOffset { get; }
        public int? PreviousOffset { get; }
        public int ExaminedForFilter { get; }
        public bool ReusedFilter { get; }
        internal HrPage(List<HrRow> rows,int registered,int matches,int offset,int pageSize,int examined,bool reused)
        {
            Rows=rows.AsReadOnly(); TotalRegistered=registered; TotalMatches=matches; Offset=offset;
            NextOffset=(long)offset+rows.Count<matches && rows.Count>0?(int?)(offset+rows.Count):null;
            PreviousOffset=offset>0?(int?)Math.Max(0,offset-pageSize):null;
            ExaminedForFilter=examined; ReusedFilter=reused;
        }
    }

    // Immutable committed snapshot, built on a persistence worker.
    // Sorted name/ID order; direct ID lookup and per-source/branch/role indexes.
    // Substring search scans only the smallest applicable candidate index, once
    // per criteria/snapshot. Paging reuses that match set, not a new roster scan.
    public sealed class PersonnelReadIndex
    {
        private readonly PersonnelEntry[] rows;
        private readonly ServiceBranch?[] branches;
        private readonly long[] preferenceRevisions;
        private readonly Dictionary<string,ParticipationMode> unregisteredRestrictions=
            new Dictionary<string,ParticipationMode>(StringComparer.Ordinal);
        private readonly Dictionary<string,int> byId=new Dictionary<string,int>(StringComparer.Ordinal);
        private readonly Dictionary<string,List<int>> byRole=new Dictionary<string,List<int>>(StringComparer.Ordinal);
        private readonly Dictionary<PersonnelSource,List<int>> bySource=new Dictionary<PersonnelSource,List<int>>();
        private readonly Dictionary<ServiceBranch,List<int>> byBranch=new Dictionary<ServiceBranch,List<int>>();
        public string ChannelId { get; }
        public string ProfileId { get; }
        public long JournalRevision { get; }
        public int Count => rows.Length;
        public int EligibleCount { get; }

        internal PersonnelReadIndex(string channel,string profile,long revision,
            IEnumerable<PersonnelEntry> source,ServiceRoleCatalog catalog,IReadOnlyDictionary<string,long> revisions,
            IReadOnlyDictionary<string,ParticipationMode> restrictions)
        {
            ChannelId=channel; ProfileId=profile; JournalRevision=revision;
            foreach(var pair in restrictions)unregisteredRestrictions.Add(pair.Key,pair.Value);
            var sorted=new List<PersonnelEntry>(source);
            sorted.Sort((a,b)=>{
                int name=StringComparer.OrdinalIgnoreCase.Compare(a.Alias,b.Alias);
                return name!=0?name:StringComparer.Ordinal.Compare(a.ViewerId,b.ViewerId);
            });
            rows=sorted.ToArray(); branches=new ServiceBranch?[rows.Length];
            preferenceRevisions=new long[rows.Length];
            int eligible=0;
            for(int i=0;i<rows.Length;i++)
            {
                var row=rows[i];
                long version;
                preferenceRevisions[i]=revisions.TryGetValue(row.ViewerId,out version)?version:1;
                byId.Add(row.ViewerId,i);
                Add(bySource,row.Source,i);
                if(row.ServiceRoleId!=null)
                {
                    Add(byRole,row.ServiceRoleId,i);
                    var role=catalog.Find(row.ServiceRoleId);
                    if(role!=null) { branches[i]=role.Branch; Add(byBranch,role.Branch,i); }
                }
                if(row.Eligible) eligible++;
            }
            EligibleCount=eligible;
        }
        private static void Add<TKey>(Dictionary<TKey,List<int>> map,TKey key,int row)
        {
            List<int> list;
            if(!map.TryGetValue(key,out list)) { list=new List<int>(); map.Add(key,list); }
            list.Add(row);
        }
        private static IReadOnlyList<int> Bucket<TKey>(Dictionary<TKey,List<int>> map,TKey key)
        {
            List<int> list;
            return map.TryGetValue(key,out list)?(IReadOnlyList<int>)list:Array.Empty<int>();
        }
        private static IReadOnlyList<int> Narrower(IReadOnlyList<int> first,IReadOnlyList<int> second) =>
            first==null||second.Count<first.Count?second:first;

        public PersonnelEntry Find(string id)
        {
            int index;
            return id!=null&&byId.TryGetValue(id,out index)?rows[index]:null;
        }

        internal IEnumerable<PersonnelEntry> EntriesForRole(string roleId)
        {
            foreach (int position in Bucket(byRole, roleId)) yield return rows[position];
        }

        public PersonnelPreferenceSnapshot FindPreference(string id)
        {
            int i;
            return id!=null&&byId.TryGetValue(id,out i)?new PersonnelPreferenceSnapshot(rows[i],preferenceRevisions[i]):null;
        }

        public ParticipationMode ParticipationFor(string id)
        {
            if(string.IsNullOrWhiteSpace(id))return ParticipationMode.Retired;
            var person=Find(id);
            if(person!=null)return ParticipationPolicy.ModeOf(person);
            ParticipationMode mode;
            return unregisteredRestrictions.TryGetValue(id,out mode)?mode:ParticipationMode.Automatic;
        }

        internal sealed class Matches
        {
            internal readonly List<int> Positions;
            internal readonly int Examined;
            internal Matches(List<int> positions,int examined){Positions=positions;Examined=examined;}
        }
        internal void CheckScope(HrCriteria criteria)
        {
            if(criteria==null) throw new ArgumentNullException(nameof(criteria));
            if(criteria.Presence!=null &&
                (criteria.Presence.ChannelId!=ChannelId || criteria.Presence.ProfileId!=ProfileId))
                throw new ArgumentException("Foreign presence scope.");
        }

        internal Matches Filter(HrCriteria criteria,Func<bool> superseded)
        {
            CheckScope(criteria);
            IReadOnlyList<int> candidates=null;
            if(criteria.Source.HasValue) candidates=Narrower(candidates,Bucket(bySource,criteria.Source.Value));
            if(criteria.Branch.HasValue) candidates=Narrower(candidates,Bucket(byBranch,criteria.Branch.Value));
            if(criteria.RoleId!=null) candidates=Narrower(candidates,Bucket(byRole,criteria.RoleId));
            int count=candidates==null?rows.Length:candidates.Count;
            var selected=new List<int>();
            for(int n=0;n<count;n++)
            {
                if((n&63)==0 && superseded()) return null;
                int i=candidates==null?n:candidates[n];
                var row=rows[i];
                if(criteria.Source.HasValue&&row.Source!=criteria.Source.Value)continue;
                if(criteria.Branch.HasValue&&branches[i]!=criteria.Branch.Value)continue;
                if(criteria.RoleId!=null&&row.ServiceRoleId!=criteria.RoleId)continue;
                if(criteria.Eligibility==HrEligibilityFilter.Eligible&&!row.Eligible)continue;
                if(criteria.Eligibility==HrEligibilityFilter.Inactive&&row.Eligible)continue;
                bool aboard=criteria.Presence!=null&&criteria.Presence.Contains(row.ViewerId);
                if(criteria.PresenceFilter==HrPresenceFilter.Aboard&&!aboard)continue;
                if(criteria.PresenceFilter==HrPresenceFilter.Elsewhere&&aboard)continue;
                if(criteria.Search.Length>0&&row.Alias.IndexOf(criteria.Search,StringComparison.OrdinalIgnoreCase)<0)continue;
                selected.Add(i);
            }
            return superseded()?null:new Matches(selected,count);
        }

        internal HrPage Page(Matches matches,HrCriteria criteria,int offset,int size,bool reused)
        {
            // Clamp a removed/out-of-range page to its last valid page, not an
            // empty screen. UI can reset to zero when criteria changes.
            int total=matches.Positions.Count;
            int actual=total==0?0:Math.Min(offset,((total-1)/size)*size);
            var result=new List<HrRow>(size);
            for(int n=actual;n<total&&result.Count<size;n++)
            {
                int i=matches.Positions[n];
                bool? aboard=criteria.Presence==null?(bool?)null:criteria.Presence.Contains(rows[i].ViewerId);
                result.Add(new HrRow(rows[i],branches[i],aboard,preferenceRevisions[i]));
            }
            return new HrPage(result,rows.Length,total,actual,size,reused?0:matches.Examined,reused);
        }
    }
}
