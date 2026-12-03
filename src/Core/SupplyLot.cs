using System;
using System.Collections.Generic;

namespace DisposablePersonnel.Core
{
    public enum SupplyBucket { QuantumLinked, ExaminedUnused, Reclaimed, NormallyExtracted, ExpendedOrLost, Unresolved }

    // Accounting for one previously VERIFIED stock-backed native transfer.
    // This class does not remove/create native items, reserve stock, prove provenance
    // or persist receipts. The game adapter and durable store must supply that proof.
    public sealed class SupplyLot
    {
        private sealed class Move
        {
            internal readonly SupplyBucket From, To;
            internal readonly int Quantity;
            internal Move(SupplyBucket from, SupplyBucket to, int quantity) { From = from; To = to; Quantity = quantity; }
        }
        private readonly int[] quantities = new int[6];
        private readonly Dictionary<string, Move> receipts = new Dictionary<string, Move>(StringComparer.Ordinal);
        public string SaveLineageId { get; }
        public string MissionId { get; }
        public string LotId { get; }
        public string ProvenanceId { get; }
        public int Issued { get; }
        public SupplyLot(string saveLineageId, string missionId, string lotId, string provenanceId, int verifiedIssued)
        {
            SaveLineageId = Guard.Id(saveLineageId, nameof(saveLineageId));
            MissionId = Guard.Id(missionId, nameof(missionId));
            LotId = Guard.Id(lotId, nameof(lotId));
            ProvenanceId = Guard.Id(provenanceId, nameof(provenanceId));
            if (verifiedIssued <= 0) throw new ArgumentOutOfRangeException(nameof(verifiedIssued));
            Issued = verifiedIssued;
            quantities[(int)SupplyBucket.QuantumLinked] = verifiedIssued;
        }

        private static bool Defined(SupplyBucket bucket) => Enum.IsDefined(typeof(SupplyBucket), bucket);
        public int Quantity(SupplyBucket bucket)
        {
            if (!Defined(bucket)) throw new ArgumentOutOfRangeException(nameof(bucket));
            return quantities[(int)bucket];
        }
        public bool Conserved
        {
            get
            {
                long sum = 0;
                foreach (int count in quantities) { if (count < 0) return false; sum += count; }
                return sum == Issued;
            }
        }
        private static bool CanMove(SupplyBucket from, SupplyBucket to)
        {
            if (!Defined(from) || !Defined(to) || from == to) return false;
            switch (from)
            {
                case SupplyBucket.QuantumLinked: return true;
                case SupplyBucket.ExaminedUnused: return to != SupplyBucket.QuantumLinked;
                // Only an independently verified reconciliation may call this transition.
                case SupplyBucket.Unresolved: return true;
                default: return false; // final buckets cannot be returned to deployed stock
            }
        }

        public MutationResult RecordVerifiedMove(string saveLineageId, string missionId, string operationId,
            SupplyBucket from, SupplyBucket to, int quantity)
        {
            Guard.Id(operationId, nameof(operationId));
            if (!StringComparer.Ordinal.Equals(saveLineageId, SaveLineageId) ||
                !StringComparer.Ordinal.Equals(missionId, MissionId)) return MutationResult.Rejected;
            Move old;
            if (receipts.TryGetValue(operationId, out old))
                return old.From == from && old.To == to && old.Quantity == quantity ? MutationResult.Duplicate : MutationResult.Conflict;
            if (quantity <= 0 || !CanMove(from, to) || Quantity(from) < quantity) return MutationResult.Rejected;
            // In-memory, single-owner model: production implementation must atomically persist the intent/result.
            receipts.Add(operationId, new Move(from, to, quantity));
            quantities[(int)from] -= quantity;
            quantities[(int)to] += quantity;
            return MutationResult.Applied;
        }
    }
}
