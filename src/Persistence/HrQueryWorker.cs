using System;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum HrQueryPhase { Idle, Searching, Ready, Failed, Closed }

    public sealed class HrQueryStatus
    {
        public long RequestId { get; }
        public long? JournalRevision { get; }
        public HrQueryPhase Phase { get; }
        public HrPage Page { get; }
        public string ErrorCode { get; }
        internal HrQueryStatus(long request,long? revision,HrQueryPhase phase,HrPage page=null,string error=null)
        { RequestId=request;JournalRevision=revision;Phase=phase;Page=page;ErrorCode=error; }
    }

    // One active query + one replaceable pending request. The short metadata
    // lock is never held during filtering, sorting, paging, or file I/O.
    // Poll Status from native UI; no worker callback touches game objects.
    public sealed class HrQueryWorker : IDisposable
    {
        private sealed class Request
        {
            internal readonly long Id;
            internal readonly PersonnelReadIndex Index;
            internal readonly HrCriteria Criteria;
            internal readonly int Offset,Size;
            internal Request(long id,PersonnelReadIndex index,HrCriteria criteria,int offset,int size)
            { Id=id;Index=index;Criteria=criteria;Offset=offset;Size=size; }
        }
        private readonly object gate=new object();
        private Request pending;
        private long sequence;
        private bool running,closed;
        private HrQueryStatus status=new HrQueryStatus(0,null,HrQueryPhase.Idle);
        // Accessed only by the serialized pump.
        private PersonnelReadIndex cachedIndex;
        private HrCriteria cachedCriteria;
        private PersonnelReadIndex.Matches cachedMatches;
        public string ChannelId { get; }
        public string ProfileId { get; }
        public HrQueryStatus Status => Volatile.Read(ref status);

        public HrQueryWorker(string channel,string profile)
        {
            if(string.IsNullOrWhiteSpace(channel)||string.IsNullOrWhiteSpace(profile))
                throw new ArgumentException("Query scope required.");
            ChannelId=channel;ProfileId=profile;
        }

        public long Submit(PersonnelReadIndex index,HrCriteria criteria,int offset=0,int pageSize=50)
        {
            if(index==null||index.ChannelId!=ChannelId||index.ProfileId!=ProfileId)
                throw new ArgumentException("Wrong registry scope.",nameof(index));
            index.CheckScope(criteria);
            if(offset<0||pageSize<1||pageSize>RosterSnapshot.MaximumPageSize) throw new ArgumentOutOfRangeException();
            lock(gate)
            {
                if(closed)throw new ObjectDisposedException(nameof(HrQueryWorker));
                long id=Interlocked.Increment(ref sequence);
                pending=new Request(id,index,criteria,offset,pageSize);
                Volatile.Write(ref status,new HrQueryStatus(id,index.JournalRevision,HrQueryPhase.Searching));
                if(!running)
                {
                    running=true;
                    Task.Run((Action)Pump);
                }
                return id;
            }
        }

        private bool Superseded(long id) => Volatile.Read(ref sequence)!=id;

        private void Pump()
        {
            while(true)
            {
                Request request;
                lock(gate)
                {
                    if(closed||pending==null)
                    {
                        running=false;
                        if(closed) {cachedIndex=null;cachedCriteria=null;cachedMatches=null;}
                        return;
                    }
                    request=pending; pending=null;
                }
                HrQueryStatus result;
                try
                {
                    bool reused=ReferenceEquals(cachedIndex,request.Index)&&
                        ReferenceEquals(cachedCriteria,request.Criteria)&&cachedMatches!=null;
                    var matches=reused?cachedMatches:
                        request.Index.Filter(request.Criteria,()=>Superseded(request.Id));
                    if(matches==null||Superseded(request.Id))continue;
                    cachedIndex=request.Index;cachedCriteria=request.Criteria;cachedMatches=matches;
                    var page=request.Index.Page(matches,request.Criteria,request.Offset,request.Size,reused);
                    result=new HrQueryStatus(request.Id,request.Index.JournalRevision,HrQueryPhase.Ready,page);
                }
                catch(Exception)
                {
                    result=new HrQueryStatus(request.Id,request.Index.JournalRevision,HrQueryPhase.Failed,error:"query-failed");
                }
                lock(gate)
                {
                    if(!closed&&!Superseded(request.Id))Volatile.Write(ref status,result);
                }
            }
        }

        // Closing HR invalidates any result in flight, without waiting for a worker.
        public void Dispose()
        {
            lock(gate)
            {
                if(closed)return;
                closed=true;pending=null;
                long id=Interlocked.Increment(ref sequence);
                Volatile.Write(ref status,new HrQueryStatus(id,null,HrQueryPhase.Closed));
                if(!running){cachedIndex=null;cachedCriteria=null;cachedMatches=null;}
            }
        }
    }
}
