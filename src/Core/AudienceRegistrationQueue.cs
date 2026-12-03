using System;
using System.Collections.Generic;

namespace DisposablePersonnel.Core
{
    public enum RegistrationAdmission { Queued, Coalesced, Full, Closed, Rejected }
    public enum RegistrationOutcome { Created, Updated, Unchanged, Rejected }

    public sealed class RegistrationBatch
    {
        public long Id { get; }
        public IReadOnlyList<PersonnelEntry> Candidates { get; }
        internal RegistrationBatch(long id,List<PersonnelEntry> candidates)
        { Id = id; Candidates = candidates.AsReadOnly(); }
    }

    public sealed class RegistrationProgress
    {
        public long Admitted { get; }
        public long Processed { get; }
        public long Created { get; }
        public long Updated { get; }
        public long Unchanged { get; }
        public long Rejected { get; }
        public long Coalesced { get; }
        public long BackpressureAttempts { get; }
        public int Pending { get; }
        public bool SourceComplete { get; }
        public long? Total { get; }
        public bool Complete => SourceComplete && Pending == 0;
        public double? Fraction => Total.HasValue
            ? (Total.Value == 0 ? (Complete ? 1.0 : 0.0) :
                (Complete ? 1.0 : Math.Min(0.999, (double)Processed / Total.Value)))
            : (double?)null;
        internal RegistrationProgress(long admitted,long created,long updated,long unchanged,long rejected,
            long coalesced,long backpressure,int pending,bool sourceComplete,long? total)
        {
            Admitted = admitted; Created = created; Updated = updated; Unchanged = unchanged; Rejected = rejected;
            Processed = checked(created+updated+unchanged+rejected);
            Coalesced = coalesced; BackpressureAttempts = backpressure; Pending = pending;
            SourceComplete = sourceComplete; Total = total;
        }
    }

    // Bounded reference queue, owned by one background coordinator. No locks, no
    // blocking calls, no DB inside. Producers hand candidates through a bounded
    // mailbox; persist each batch idempotently before acknowledging. The game
    // thread reads immutable progress only. Coalesces pending/in-flight identities,
    // not an unbounded set of all historically seen viewers.
    public sealed class AudienceRegistrationQueue
    {
        public const int MaximumCapacity = 4096;
        public const int MaximumBatch = 128;
        private readonly Queue<PersonnelEntry> waiting = new Queue<PersonnelEntry>();
        private readonly HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
        private readonly long? expectedTotal;
        private RegistrationBatch inFlight;
        private long batchSequence, admitted, created, updated, unchanged, rejected, coalesced, backpressure;
        private bool sealedSource;
        public string ChannelId { get; }
        public int Capacity { get; }
        public int BatchSize { get; }
        public RegistrationBatch InFlight => inFlight;

        // knownTotal is optional and only supplied for a stable, deduplicated input
        // snapshot. A dynamic provider list is indeterminate until its source seals.
        public AudienceRegistrationQueue(string channelId,int capacity = 2048,int batchSize = 64,long? knownTotal = null)
        {
            ChannelId = Guard.Id(channelId,nameof(channelId));
            if (capacity < 1 || capacity > MaximumCapacity) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (batchSize < 1 || batchSize > MaximumBatch || batchSize > capacity) throw new ArgumentOutOfRangeException(nameof(batchSize));
            if (knownTotal.HasValue && knownTotal.Value < 0) throw new ArgumentOutOfRangeException(nameof(knownTotal));
            Capacity = capacity; BatchSize = batchSize; expectedTotal = knownTotal;
        }

        public RegistrationAdmission TryEnqueue(PersonnelEntry person)
        {
            if (sealedSource) return RegistrationAdmission.Closed;
            if (person == null || person.ChannelId != ChannelId || !person.Eligible ||
                person.ViewerId.Length > 128 || person.Alias.Length > OfflineNames.MaximumAliasLength)
                return RegistrationAdmission.Rejected;
            if (active.Contains(person.ViewerId))
            {
                coalesced++;
                return RegistrationAdmission.Coalesced;
            }
            if (active.Count >= Capacity)
            {
                backpressure++;
                return RegistrationAdmission.Full;
            }
            active.Add(person.ViewerId);
            waiting.Enqueue(person);
            admitted++;
            return RegistrationAdmission.Queued;
        }

        // One bounded outstanding batch. Failed/transient storage attempts keep
        // exactly the same in-flight batch; retry against idempotent durable keys.
        public RegistrationBatch TakeBatch()
        {
            if (inFlight != null || waiting.Count == 0) return null;
            var candidates = new List<PersonnelEntry>(Math.Min(BatchSize,waiting.Count));
            while (candidates.Count < BatchSize && waiting.Count > 0) candidates.Add(waiting.Dequeue());
            inFlight = new RegistrationBatch(checked(++batchSequence),candidates);
            return inFlight;
        }

        // Caller supplies terminal per-candidate outcomes only after verified
        // persistence/rejection. Invalid or stale acknowledgement changes nothing.
        public bool Acknowledge(RegistrationBatch batch,IReadOnlyList<RegistrationOutcome> outcomes)
        {
            if (batch == null || !ReferenceEquals(inFlight,batch) || outcomes == null ||
                outcomes.Count != batch.Candidates.Count) return false;
            foreach (var outcome in outcomes)
                if (!Enum.IsDefined(typeof(RegistrationOutcome),outcome)) return false;
            for (int i = 0; i < outcomes.Count; i++)
            {
                switch (outcomes[i])
                {
                    case RegistrationOutcome.Created: created++; break;
                    case RegistrationOutcome.Updated: updated++; break;
                    case RegistrationOutcome.Unchanged: unchanged++; break;
                    case RegistrationOutcome.Rejected: rejected++; break;
                }
                active.Remove(batch.Candidates[i].ViewerId);
            }
            inFlight = null;
            return true;
        }

        // Only finite imports seal. A live stream admission queue stays open.
        public void SealSource() { sealedSource = true; }

        public RegistrationProgress Progress()
        {
            long? total = sealedSource ? admitted :
                (expectedTotal.HasValue && expectedTotal.Value >= admitted ? expectedTotal : null);
            return new RegistrationProgress(admitted,created,updated,unchanged,rejected,coalesced,
                backpressure,active.Count,sealedSource,total);
        }
    }
}
