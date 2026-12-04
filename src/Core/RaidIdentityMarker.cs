using System;

namespace DisposablePersonnel.Core
{
    // Versioned, opaque identifiers owned by the mod. The native adapter must
    // obtain these independently from the successfully loaded session and
    // active dungeon body, not copy one observed marker into both arguments.
    public sealed class RaidIdentityMarker
    {
        public const string StorageKey = "mrcalzon02.disposablepersonnel.raid.v1";
        private const string Prefix = "dp1:";
        public Guid CampaignId { get; }
        public Guid RaidId { get; }

        private RaidIdentityMarker(Guid campaignId, Guid raidId)
        {
            CampaignId = campaignId;
            RaidId = raidId;
        }

        // Allocate only after the adapter has established a fresh campaign
        // lineage or successful fresh raid, before its first native save.
        public static RaidIdentityMarker CreateFresh(Guid verifiedCampaignId)
        {
            if (verifiedCampaignId == Guid.Empty) throw new ArgumentException("Verified campaign ID required.");
            return new RaidIdentityMarker(verifiedCampaignId, Guid.NewGuid());
        }

        public string Encode() => Prefix + CampaignId.ToString("N") + ":" + RaidId.ToString("N");

        public static bool TryRead(string value, out RaidIdentityMarker marker)
        {
            marker = null;
            if (value == null || value.Length != Prefix.Length + 65 ||
                !value.StartsWith(Prefix, StringComparison.Ordinal) || value[36] != ':') return false;
            if (!Guid.TryParseExact(value.Substring(4, 32), "N", out var campaign) ||
                !Guid.TryParseExact(value.Substring(37, 32), "N", out var raid) ||
                campaign == Guid.Empty || raid == Guid.Empty) return false;
            var parsed = new RaidIdentityMarker(campaign, raid);
            if (!StringComparer.Ordinal.Equals(value, parsed.Encode())) return false;
            marker = parsed;
            return true;
        }

        // An interrupted save can mix a session and body from different raids.
        // Neither an unmarked legacy save nor a partially marked one can select.
        public static DeploymentKey Match(string sessionMarker, string dungeonMarker)
        {
            if (!TryRead(sessionMarker, out var session) || !TryRead(dungeonMarker, out var dungeon) ||
                session.CampaignId != dungeon.CampaignId || session.RaidId != dungeon.RaidId) return null;
            return new DeploymentKey(session.CampaignId.ToString("N"), session.RaidId.ToString("N"));
        }
    }
}
