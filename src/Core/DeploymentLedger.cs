using System;
using System.Collections.Generic;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DisposablePersonnel.Persistence")]

namespace DisposablePersonnel.Core
{
    public enum MutationResult { Applied, Duplicate, Conflict, Rejected }
    public enum MissionOutcome { Extracted, Died, Abandoned, Other }

    // SaveLineageId must be supplied by a verified adapter; native mission IDs alone are insufficient.
    public sealed class DeploymentKey : IEquatable<DeploymentKey>
    {
        public string SaveLineageId { get; }
        public string NativeMissionId { get; }
        public DeploymentKey(string saveLineageId, string nativeMissionId)
        {
            SaveLineageId = Guard.Id(saveLineageId, nameof(saveLineageId));
            NativeMissionId = Guard.Id(nativeMissionId, nameof(nativeMissionId));
        }
        public bool Equals(DeploymentKey other) =>
            other != null && StringComparer.Ordinal.Equals(SaveLineageId, other.SaveLineageId)
                && StringComparer.Ordinal.Equals(NativeMissionId, other.NativeMissionId);
        public override bool Equals(object obj) => Equals(obj as DeploymentKey);
        public override int GetHashCode()
        {
            unchecked { return StringComparer.Ordinal.GetHashCode(SaveLineageId) * 397 ^ StringComparer.Ordinal.GetHashCode(NativeMissionId); }
        }
    }

    public sealed class MissionResult
    {
        public MissionOutcome Outcome { get; }
        public int? ConfirmedKills { get; }
        public int? SurvivalTurns { get; }
        public MissionResult(MissionOutcome outcome, int? confirmedKills, int? survivalTurns)
        {
            if (!Enum.IsDefined(typeof(MissionOutcome), outcome)) throw new ArgumentOutOfRangeException(nameof(outcome));
            if (confirmedKills.HasValue && confirmedKills.Value < 0) throw new ArgumentOutOfRangeException(nameof(confirmedKills));
            if (survivalTurns.HasValue && survivalTurns.Value < 0) throw new ArgumentOutOfRangeException(nameof(survivalTurns));
            Outcome = outcome; ConfirmedKills = confirmedKills; SurvivalTurns = survivalTurns;
        }
        internal bool Same(MissionResult other) => Outcome == other.Outcome &&
            ConfirmedKills == other.ConfirmedKills && SurvivalTurns == other.SurvivalTurns;
    }

    public sealed class CareerTotals
    {
        public int Assigned { get; internal set; }
        public int Finalized { get; internal set; }
        public int Extracted { get; internal set; }
        public int Casualties { get; internal set; }
        public int Abandoned { get; internal set; }
        public int Other { get; internal set; }
        public long KnownKills { get; internal set; }
        public int DeploymentsWithKnownKills { get; internal set; }
        public int? LongestKnownTurns { get; internal set; }
    }

    // In-memory single-owner reference model. NOT crash-durable; only verified native
    // assignments/results may enter the eventual durable equivalent.
    public sealed class DeploymentLedger
    {
        private sealed class Entry
        {
            internal readonly string ViewerId, RoleId;
            internal MissionResult Result;
            internal Entry(string viewerId, string roleId) { ViewerId = viewerId; RoleId = roleId; }
        }
        private readonly Dictionary<DeploymentKey, Entry> entries = new Dictionary<DeploymentKey, Entry>();
        public string ChannelId { get; }
        public DeploymentLedger(string channelId) { ChannelId = Guard.Id(channelId, nameof(channelId)); }

        public MutationResult RecordAssignment(DeploymentKey key, PersonnelEntry person,
            ServiceRoleCatalog catalog, string actualCloneRoleId)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (person == null || !StringComparer.Ordinal.Equals(ChannelId, person.ChannelId)) return MutationResult.Rejected;
            Entry old;
            if (entries.TryGetValue(key, out old))
                return StringComparer.Ordinal.Equals(old.ViewerId, person.ViewerId) &&
                    StringComparer.Ordinal.Equals(old.RoleId, actualCloneRoleId) ? MutationResult.Duplicate : MutationResult.Conflict;
            // Primary player clone only. Bot support uses a separate native binding receipt.
            if (catalog == null || !catalog.CanBindTactical(person, actualCloneRoleId, ServiceBranch.Clone))
                return MutationResult.Rejected;
            entries.Add(key, new Entry(person.ViewerId, actualCloneRoleId));
            return MutationResult.Applied;
        }

        public MutationResult RecordResult(DeploymentKey key, MissionResult result)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (result == null) throw new ArgumentNullException(nameof(result));
            Entry entry;
            if (!entries.TryGetValue(key, out entry)) return MutationResult.Rejected;
            if (entry.Result != null) return entry.Result.Same(result) ? MutationResult.Duplicate : MutationResult.Conflict;
            entry.Result = result;
            return MutationResult.Applied;
        }

        // Aggregate only finalized, verified outcomes. Unknown kill/turn metrics are not zero observations.
        public CareerTotals GetCareer(string viewerId)
        {
            Guard.Id(viewerId, nameof(viewerId));
            var totals = new CareerTotals();
            foreach (var entry in entries.Values)
            {
                if (!StringComparer.Ordinal.Equals(entry.ViewerId, viewerId)) continue;
                totals.Assigned++;
                if (entry.Result == null) continue;
                var result = entry.Result;
                totals.Finalized++;
                switch (result.Outcome)
                {
                    case MissionOutcome.Extracted: totals.Extracted++; break;
                    case MissionOutcome.Died: totals.Casualties++; break;
                    case MissionOutcome.Abandoned: totals.Abandoned++; break;
                    case MissionOutcome.Other: totals.Other++; break;
                }
                if (result.ConfirmedKills.HasValue)
                {
                    totals.KnownKills += result.ConfirmedKills.Value;
                    totals.DeploymentsWithKnownKills++;
                }
                if (result.SurvivalTurns.HasValue &&
                    (!totals.LongestKnownTurns.HasValue || result.SurvivalTurns.Value > totals.LongestKnownTurns.Value))
                    totals.LongestKnownTurns = result.SurvivalTurns;
            }
            return totals;
        }
    }
}
