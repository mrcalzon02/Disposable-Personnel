using System;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Presentation
{
    public enum RosterBrowserPhase { Closed, Loading, Searching, Ready, Failed }
    public enum PersonnelCareerPhase { Closed, Loading, Ready, Failed }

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

    public sealed class PersonnelCareerView
    {
        public PersonnelCareerPhase Phase { get; }
        public string Alias { get; }
        public CareerTotals Totals { get; }

        internal PersonnelCareerView(PersonnelCareerPhase phase, string alias = null, CareerTotals totals = null)
        { Phase = phase; Alias = alias; Totals = totals; }
    }

    // Presentation-thread controller; native code polls Tick. At most one disk
    // load and one query pump, no database or roster scan on the caller thread.
    public sealed class RosterBrowser : IDisposable
    {
        public const int PageSize = 8;
        private static readonly RosterBrowserView LoadingView = new RosterBrowserView(RosterBrowserPhase.Loading);
        private static readonly PersonnelCareerView ClosedCareer = new PersonnelCareerView(PersonnelCareerPhase.Closed);
        private readonly PersonnelDatabaseFiles files;
        private readonly ServiceRoleCatalog roles;
        private readonly Func<PersonnelReadIndex> importIndex;
        private readonly Func<bool> scopeAvailable;
        public bool ScopeAvailable => !disposed && (scopeAvailable?.Invoke() ?? true);
        private readonly MissionResultService results;
        private PersonnelReadIndex index, observedImport;
        private HrQueryWorker query;
        private Task<PersonnelReadIndex> loading;
        private long expected, generation, loadGeneration;
        private PersonnelReadIndex loadIndex;
        private HrCriteria criteria = new HrCriteria();
        private int offset;
        private bool open, disposed, refreshRequested;
        private PersonnelEntry selectedPerson;
        private Task<CareerTotals> readingCareer;
        private CancellationTokenSource careerCancellation;
        public RosterBrowserView View { get; private set; } = new RosterBrowserView(RosterBrowserPhase.Closed);
        public PersonnelCareerView Career { get; private set; } = ClosedCareer;
        public string Search => criteria.Search;
        public HrEligibilityFilter Eligibility => criteria.Eligibility;

        public RosterBrowser(PersonnelDatabaseFiles files, ServiceRoleCatalog roles, Func<PersonnelReadIndex> importIndex = null,
            Func<bool> scopeAvailable = null)
        {
            this.files=files ?? throw new ArgumentNullException(nameof(files));
            this.roles=roles ?? throw new ArgumentNullException(nameof(roles));
            this.importIndex=importIndex;
            this.scopeAvailable=scopeAvailable;
            results = new MissionResultService(files);
        }

        public void Open()
        {
            if (disposed) throw new ObjectDisposedException(nameof(RosterBrowser));
            if (open || !ScopeAvailable) return;
            open=true; generation++;
            query=new HrQueryWorker(files.ChannelId,files.ProfileId);
            index=null; observedImport=importIndex?.Invoke(); offset=0;
            View=LoadingView;
            Refresh();
        }

        public void Refresh()
        {
            if (!open || !ScopeAvailable) return;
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
            if (!open || !ScopeAvailable) return;
            search=(search??"").Trim();
            if (search.Length>OfflineNames.MaximumAliasLength) search=search.Substring(0,OfflineNames.MaximumAliasLength);
            if (criteria.Search==search && criteria.Eligibility==eligibility) return;
            criteria=new HrCriteria(search,eligibility:eligibility);
            offset=0;
            if(index!=null)Submit();
        }

        public void Next()
        {
            if (!ScopeAvailable || !View.CanNext) return;
            offset=View.Page.NextOffset.Value; Submit();
        }

        public void Previous()
        {
            if (!ScopeAvailable || !View.CanPrevious) return;
            offset=View.Page.PreviousOffset.Value; Submit();
        }

        private void Submit()
        {
            expected=query.Submit(index,criteria,offset,PageSize);
            View=new RosterBrowserView(RosterBrowserPhase.Searching);
        }

        public bool OpenCareer(int rowIndex)
        {
            var page = View.Page;
            if (!ScopeAvailable || !open || View.Phase != RosterBrowserPhase.Ready || page == null ||
                rowIndex < 0 || rowIndex >= page.Rows.Count) return false;

            CloseCareer();
            selectedPerson = page.Rows[rowIndex].Person;
            Career = new PersonnelCareerView(PersonnelCareerPhase.Loading, selectedPerson.Alias);
            TickCareer();
            return true;
        }

        public void CloseCareer()
        {
            selectedPerson = null;
            Career = ClosedCareer;
            careerCancellation?.Cancel();
        }

        private void TickCareer()
        {
            if (readingCareer != null)
            {
                if (!readingCareer.IsCompleted) return;
                var completed = readingCareer;
                readingCareer = null;
                bool cancelled = careerCancellation.IsCancellationRequested;
                careerCancellation.Dispose();
                careerCancellation = null;
                var ignored = completed.Exception;
                if (!cancelled && selectedPerson != null)
                {
                    Career = completed.Status == TaskStatus.RanToCompletion
                        ? new PersonnelCareerView(PersonnelCareerPhase.Ready, selectedPerson.Alias, completed.Result)
                        : new PersonnelCareerView(PersonnelCareerPhase.Failed, selectedPerson.Alias);
                }
            }

            if (selectedPerson == null || Career.Phase != PersonnelCareerPhase.Loading) return;
            careerCancellation = new CancellationTokenSource();
            try { readingCareer = results.ReadCareerAsync(selectedPerson.ViewerId, careerCancellation.Token); }
            catch (ArgumentException)
            {
                careerCancellation.Dispose();
                careerCancellation = null;
                Career = new PersonnelCareerView(PersonnelCareerPhase.Failed, selectedPerson.Alias);
            }
        }

        public void Tick()
        {
            // Invalidate rows and cancel dossiers before consuming late worker results.
            if (open && !ScopeAvailable) Close();
            TickCareer();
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
            CloseCareer();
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
            var career = readingCareer;
            var cancellation = careerCancellation;
            if (career != null) _ = career.ContinueWith(t =>
            {
                var ignored = t.Exception;
                cancellation.Dispose();
            }, TaskScheduler.Default);
            readingCareer = null;
            careerCancellation = null;
        }
    }
}
