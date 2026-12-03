using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum ImportPhase { Opening, Reading, Processing, Completed, Canceled, Failed, Paused }

    // Immutable snapshot; safe to read on the game thread without taking a lock.
    public sealed class PersonnelImportStatus
    {
        public ImportPhase Phase { get; }
        public RegistrationProgress Registration { get; }
        public long RowsRead { get; }
        public long AdmissionRejected { get; }
        public long DuplicateRows { get; }
        public long? TotalRows { get; }
        public long RecoveredTailBytes { get; }
        public string ErrorCode { get; }
        public int PeakPending { get; }
        public long HandledRows => Registration.Processed+AdmissionRejected+DuplicateRows;
        public double? Fraction => Phase==ImportPhase.Completed?1.0:
            TotalRows.HasValue && TotalRows.Value>0
                ? (double?)Math.Min(0.999,(double)HandledRows/TotalRows.Value) : null;
        internal PersonnelImportStatus(ImportPhase phase,RegistrationProgress registration,long rowsRead,
            long admissionRejected,long duplicateRows,long? totalRows,long recoveredTailBytes,int peakPending,string errorCode)
        {
            Phase=phase; Registration=registration; RowsRead=rowsRead; AdmissionRejected=admissionRejected;
            DuplicateRows=duplicateRows; TotalRows=totalRows; RecoveredTailBytes=recoveredTailBytes;
            PeakPending=peakPending; ErrorCode=errorCode;
        }
    }

    // Finite source worker. Source enumeration and all journal I/O occur on a
    // single background task; poll Status, never Wait/Result on the game thread.
    // Pause and cancellation are cooperative at source and transaction boundaries.
    // No live provider inbox, Unity calls, loyalty transactions or sync UI callbacks.
    public sealed class PersonnelImportJob
    {
        private PersonnelImportStatus status;
        private PersonnelReadIndex readIndex;
        private long lastIndexPublished=-1000;
        // A possibly older committed snapshot while import is running. Null until
        // the journal has opened/replayed; native UI should display loading then.
        public PersonnelReadIndex ReadIndex => Volatile.Read(ref readIndex);
        private readonly object controls = new object();
        private bool pauseRequested, cancelRequested;
        private readonly AudienceRegistrationQueue queue;
        private long? knownTotal;
        private long read, skipped, duplicateRows, recoveredTail;
        private int peakPending;
        private readonly Stopwatch clock=new Stopwatch();
        private long lastPublished=-250;
        public Task<PersonnelImportStatus> Completion { get; }
        public PersonnelImportStatus Status => Volatile.Read(ref status);

        private PersonnelImportJob(Func<PersonnelJournal> openJournal,string channel,ServiceRoleCatalog catalog,
            Func<IEnumerable<PersonnelEntry>> source,long? knownTotal,int batchSize,int seed,
            bool countStableSource=false)
        {
            if(catalog==null) throw new ArgumentNullException(nameof(catalog));
            if(source==null) throw new ArgumentNullException(nameof(source));
            if(knownTotal.HasValue && knownTotal.Value<0) throw new ArgumentOutOfRangeException(nameof(knownTotal));
            this.knownTotal=knownTotal;
            queue=new AudienceRegistrationQueue(channel,batchSize,batchSize);
            status=Snapshot(ImportPhase.Opening,null);
            Completion=Task.Run(()=>Run(openJournal,catalog,source,seed,countStableSource));
        }

        public static PersonnelImportJob Start(string trustedPath,string channelId,string profileId,
            ServiceRoleCatalog catalog,Func<IEnumerable<PersonnelEntry>> source,
            long? knownTotal=null,int batchSize=64,int? deterministicSeed=null)
        {
            return new PersonnelImportJob(()=>PersonnelJournal.Open(trustedPath,channelId,profileId),channelId,
                catalog,source,knownTotal,batchSize,deterministicSeed??Guid.NewGuid().GetHashCode());
        }

        public static PersonnelImportJob StartForProfile(PersonnelDatabaseFiles files,ServiceRoleCatalog catalog,
            Func<IEnumerable<PersonnelEntry>> source,long? knownTotal=null,int batchSize=64,
            int? deterministicSeed=null,string legacyJournalPath=null)
        {
            if(files==null)throw new ArgumentNullException(nameof(files));
            return new PersonnelImportJob(()=>files.OpenPersonnel(legacyJournalPath),files.ChannelId,
                catalog,source,knownTotal,batchSize,deterministicSeed??Guid.NewGuid().GetHashCode());
        }

        public static PersonnelImportJob StartOfflineNamesForProfile(PersonnelDatabaseFiles files,
            ServiceRoleCatalog catalog, string trustedPath, bool allowTactical = false, int batchSize = 64,
            string legacyJournalPath = null)
        {
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (string.IsNullOrWhiteSpace(trustedPath))
                throw new ArgumentException("Name file path required.", nameof(trustedPath));
            return new PersonnelImportJob(() => files.OpenPersonnel(legacyJournalPath), files.ChannelId,
                catalog, () => OfflineNameFile.Read(trustedPath, files.ChannelId, allowTactical).Entries,
                null, batchSize, Guid.NewGuid().GetHashCode(), countStableSource: true);
        }

        public void RequestPause()
        {
            lock (controls) pauseRequested = true;
        }

        public void RequestResume()
        {
            lock (controls)
            {
                pauseRequested = false;
                Monitor.Pulse(controls);
            }
        }

        public void RequestCancel()
        {
            lock (controls)
            {
                Volatile.Write(ref cancelRequested, true);
                Monitor.Pulse(controls);
            }
        }

        private bool Canceled => Volatile.Read(ref cancelRequested);

        private bool ContinueAtBoundary(ImportPhase phase)
        {
            lock (controls)
            {
                if (!pauseRequested || Canceled) return !Canceled;
                Publish(ImportPhase.Paused, force: true);
                while (pauseRequested && !Canceled) Monitor.Wait(controls);
                if (Canceled) return false;
                Publish(phase, force: true);
                return true;
            }
        }

        private PersonnelImportStatus Snapshot(ImportPhase phase,string error)
        {
            var progress=queue.Progress();
            long? total=progress.SourceComplete?read:
                (knownTotal.HasValue && knownTotal.Value>=read?knownTotal:null);
            return new PersonnelImportStatus(phase,progress,read,skipped,duplicateRows,total,recoveredTail,peakPending,error);
        }

        private PersonnelImportStatus Publish(ImportPhase phase,string error=null,bool force=false)
        {
            if(!force && clock.ElapsedMilliseconds-lastPublished<250) return Status;
            var next=Snapshot(phase,error);
            Volatile.Write(ref status,next);
            lastPublished=clock.ElapsedMilliseconds;
            return next;
        }

        private void PublishIndex(PersonnelJournal store,ServiceRoleCatalog catalog,bool force=false)
        {
            var previous=ReadIndex;
            if(previous!=null&&previous.JournalRevision==store.Revision)return;
            if(!force&&previous!=null&&previous.Count>0&&clock.ElapsedMilliseconds-lastIndexPublished<1000)return;
            var next=store.CreateReadIndex(catalog);
            Volatile.Write(ref readIndex,next);
            lastIndexPublished=clock.ElapsedMilliseconds;
        }

        private PersonnelImportStatus Run(Func<PersonnelJournal> openJournal,
            ServiceRoleCatalog catalog,Func<IEnumerable<PersonnelEntry>> source,int seed,bool countStableSource)
        {
            clock.Start();
            string phaseError="registry-open";
            bool exhausted=false;
            try
            {
                if(Canceled) return Publish(ImportPhase.Canceled,force:true);
                using(var store=openJournal())
                {
                    recoveredTail=store.RecoveredTailBytes;
                    phaseError="registry-index";
                    PublishIndex(store,catalog,true);
                    phaseError="source-read";
                    Publish(ImportPhase.Reading,force:true);
                    var random=new Random(seed);
                    var enumerable=ContinueAtBoundary(ImportPhase.Reading) ? source() : Array.Empty<PersonnelEntry>();
                    if(enumerable==null) throw new InvalidOperationException("Missing source.");
                    if (countStableSource && !Canceled && enumerable is IReadOnlyCollection<PersonnelEntry> rows)
                        knownTotal = rows.Count;
                    if (!Canceled) Publish(ImportPhase.Processing, force: true);
                    using(var iterator=enumerable.GetEnumerator())
                    {
                        while(!exhausted && !Canceled)
                        {
                            phaseError="source-read";
                            if (!ContinueAtBoundary(ImportPhase.Processing)) break;
                            // Read at most one batch of input rows. Invalid/duplicate
                            // rows cannot force an unbounded fill loop.
                            for(int i=0;i<queue.BatchSize && !Canceled;i++)
                            {
                                if(!iterator.MoveNext())
                                {
                                    exhausted=true;
                                    queue.SealSource();
                                    break;
                                }
                                read++;
                                var admitted=queue.TryEnqueue(iterator.Current);
                                switch(admitted)
                                {
                                    case RegistrationAdmission.Queued: break;
                                    case RegistrationAdmission.Coalesced: duplicateRows++; break;
                                    case RegistrationAdmission.Rejected: skipped++; break;
                                    default: throw new InvalidOperationException("Unexpected import admission.");
                                }
                            }
                            var pending = queue.Progress().Pending;
                            peakPending=Math.Max(peakPending,pending);
                            Publish(ImportPhase.Processing);
                            if (pending == 0) continue;
                            if (!ContinueAtBoundary(ImportPhase.Processing)) break;
                            var batch=queue.TakeBatch();
                            if(batch==null) continue;
                            phaseError="registry-write";
                            var outcomes=store.ApplyBatch(batch.Candidates,catalog,random);
                            if(!queue.Acknowledge(batch,outcomes)) throw new InvalidOperationException("Batch acknowledgement failed.");
                            phaseError="registry-index";
                            PublishIndex(store,catalog);
                            Publish(ImportPhase.Processing);
                        }
                    }
                    phaseError="registry-index";
                    PublishIndex(store,catalog,true);
                    phaseError="registry-close";
                }
                if(exhausted && queue.Progress().Complete) return Publish(ImportPhase.Completed,force:true);
                return Publish(ImportPhase.Canceled,force:true);
            }
            catch(Exception)
            {
                // Don't export exception text, paths, names or payloads to UI/logs.
                // Previously committed frames remain; ambiguous final write is
                // reconciled by opening/replaying the journal before another run.
                return Publish(ImportPhase.Failed,phaseError,force:true);
            }
        }
    }
}
