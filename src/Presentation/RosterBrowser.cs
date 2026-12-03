using System;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Presentation
{
    public enum RosterBrowserPhase { Closed, Loading, Searching, Ready, Failed }

    public sealed class RosterBrowserView
    {
        public RosterBrowserPhase Phase { get; }
        public HrPage Page { get; }
        public string ErrorCode { get; }
        public bool CanPrevious => Phase == RosterBrowserPhase.Ready && Page?.PreviousOffset != null;
        public bool CanNext => Phase == RosterBrowserPhase.Ready && Page?.NextOffset != null;
        internal RosterBrowserView(RosterBrowserPhase phase, HrPage page = null, string error = null)
        { Phase=phase; Page=page; ErrorCode=error; }
    }

    // Presentation-thread controller; native code polls Tick. At most one disk
    // load and one query pump, no database or roster scan on the caller thread.
    public sealed class RosterBrowser : IDisposable
    {
        public const int PageSize = 8;
        private static readonly RosterBrowserView LoadingView = new RosterBrowserView(RosterBrowserPhase.Loading);
        private readonly PersonnelDatabaseFiles files;
        private readonly ServiceRoleCatalog roles;
        private readonly Func<PersonnelReadIndex> importIndex;
        private PersonnelReadIndex index, observedImport;
        private HrQueryWorker query;
        private Task<PersonnelReadIndex> loading;
        private long expected, generation, loadGeneration;
        private PersonnelReadIndex loadIndex;
        private HrCriteria criteria = new HrCriteria();
        private int offset;
        private bool open, disposed, refreshRequested;
        public RosterBrowserView View { get; private set; } = new RosterBrowserView(RosterBrowserPhase.Closed);
        public string Search => criteria.Search;
        public HrEligibilityFilter Eligibility => criteria.Eligibility;

        public RosterBrowser(PersonnelDatabaseFiles files, ServiceRoleCatalog roles, Func<PersonnelReadIndex> importIndex = null)
        {
            this.files=files ?? throw new ArgumentNullException(nameof(files));
            this.roles=roles ?? throw new ArgumentNullException(nameof(roles));
            this.importIndex=importIndex;
        }

        public void Open()
        {
            if (disposed) throw new ObjectDisposedException(nameof(RosterBrowser));
            if (open) return;
            open=true; generation++;
            query=new HrQueryWorker(files.ChannelId,files.ProfileId);
            index=null; observedImport=importIndex?.Invoke(); offset=0;
            View=LoadingView;
            Refresh();
        }

        public void Refresh()
        {
            if (!open) return;
            if (loading!=null) { refreshRequested=true; return; }
            // An explicit refresh must read current committed storage, even
            // when a completed import still exposes an older cached snapshot.
            BeginLoad();
        }

        private void BeginLoad()
        {
            refreshRequested=false;
            loadGeneration=generation;loadIndex=index;
            View=LoadingView;
            loading=Task.Run(()=>PersonnelRosterReader.Read(files,roles));
        }

        private bool Valid(PersonnelReadIndex value) => value!=null && value.ChannelId==files.ChannelId && value.ProfileId==files.ProfileId;

        public void SetFilter(string search,HrEligibilityFilter eligibility)
        {
            if (!open) return;
            search=(search??"").Trim();
            if (search.Length>OfflineNames.MaximumAliasLength) search=search.Substring(0,OfflineNames.MaximumAliasLength);
            if (criteria.Search==search && criteria.Eligibility==eligibility) return;
            criteria=new HrCriteria(search,eligibility:eligibility);
            offset=0;
            if(index!=null)Submit();
        }

        public void Next()
        {
            if (!View.CanNext) return;
            offset=View.Page.NextOffset.Value; Submit();
        }

        public void Previous()
        {
            if (!View.CanPrevious) return;
            offset=View.Page.PreviousOffset.Value; Submit();
        }

        private void Submit()
        {
            expected=query.Submit(index,criteria,offset,PageSize);
            View=new RosterBrowserView(RosterBrowserPhase.Searching);
        }

        public void Tick()
        {
            // Observe completion even after closing, so a reopened browser never
            // launches competing readers or leaves an exception unobserved.
            if (loading!=null && loading.IsCompleted)
            {
                var done=loading; loading=null;
                if (done.Status==TaskStatus.RanToCompletion)
                {
                    if(open && generation==loadGeneration && ReferenceEquals(index,loadIndex))
                    { index=done.Result; Submit(); }
                }
                else
                {
                    var ignored=done.Exception;
                    if(open && generation==loadGeneration && ReferenceEquals(index,loadIndex))
                        View=new RosterBrowserView(RosterBrowserPhase.Failed,error:"roster-read");
                }
                loadIndex=null;
                if(open && refreshRequested)Refresh();
            }
            if (!open) return;
            var live=importIndex?.Invoke();
            if(Valid(live) && !ReferenceEquals(live,observedImport))
            {
                observedImport=live;
                if(index==null || live.JournalRevision>=index.JournalRevision)
                { index=live; Submit(); }
            }
            var result=query.Status;
            if(result.RequestId!=expected || View.Phase!=RosterBrowserPhase.Searching)return;
            if(result.Phase==HrQueryPhase.Ready)
            { offset=result.Page.Offset; View=new RosterBrowserView(RosterBrowserPhase.Ready,result.Page); }
            else if(result.Phase==HrQueryPhase.Failed)
                View=new RosterBrowserView(RosterBrowserPhase.Failed,error:result.ErrorCode);
        }

        public void Close()
        {
            open=false;generation++;refreshRequested=false;query?.Dispose();query=null;index=null;observedImport=null;
            View=new RosterBrowserView(RosterBrowserPhase.Closed);
        }

        public void Dispose()
        {
            if(disposed)return;
            Close();disposed=true;
            // Consume a fault even if the native host never ticks after destruction.
            var pending=loading;
            if(pending!=null)pending.ContinueWith(t=>{var ignored=t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
            loading=null;
        }
    }
}
