using System;

namespace DisposablePersonnel.Core
{
    // The audited native serializer writes a root JSON object beginning with
    // SaveVersion. Preserve every existing character; only insert a private
    // root member. Reads accept only our canonical envelope, not arbitrary
    // nested fields or a guessed slot identity. The native loader must still
    // parse and successfully consume the original game data.
    public static class NativeRaidEnvelope
    {
        public const int MaximumCharacters = 32 * 1024 * 1024;
        private const string NativeStart = "{\"SaveVersion\":";
        private const string Member = "\"" + RaidIdentityMarker.StorageKey + "\"";
        private const string Start = "{" + Member + ":\"";
        private const string CampaignPrefix = "dp0:";

        public static string Campaign(Guid id)
        {
            if (id == Guid.Empty) throw new ArgumentException("Campaign ID required.");
            return CampaignPrefix + id.ToString("N");
        }

        public static bool TryCampaign(string value, out Guid campaign)
        {
            campaign = Guid.Empty;
            if (value == null || value.Length != 36 || !value.StartsWith(CampaignPrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(value.Substring(4), "N", out var id) || id == Guid.Empty ||
                !StringComparer.Ordinal.Equals(value, Campaign(id))) return false;
            campaign = id;
            return true;
        }

        private static bool Valid(string value) => TryCampaign(value, out _) || RaidIdentityMarker.TryRead(value, out _);

        public static string Stamp(string nativeJson, string marker)
        {
            if (!Valid(marker) || nativeJson == null || nativeJson.Length > MaximumCharacters ||
                !nativeJson.StartsWith(NativeStart, StringComparison.Ordinal) ||
                nativeJson[nativeJson.Length - 1] != '}' ||
                nativeJson.IndexOf(Member, StringComparison.Ordinal) >= 0) return null;
            return nativeJson.Insert(1, Member + ":\"" + marker + "\",");
        }

        public static string Read(string nativeJson)
        {
            if (nativeJson == null || nativeJson.Length > MaximumCharacters + 256 ||
                !nativeJson.StartsWith(Start, StringComparison.Ordinal) ||
                nativeJson[nativeJson.Length - 1] != '}') return null;
            int end = nativeJson.IndexOf('"', Start.Length);
            if (end < 0 || (end - Start.Length != 36 && end - Start.Length != 69) ||
                end + 2 >= nativeJson.Length || nativeJson[end + 1] != ',' ||
                string.CompareOrdinal(nativeJson, end + 2, NativeStart, 1, NativeStart.Length - 1) != 0 ||
                nativeJson.IndexOf(Member, end + 2, StringComparison.Ordinal) >= 0) return null;
            string marker = nativeJson.Substring(Start.Length, end - Start.Length);
            return Valid(marker) ? marker : null;
        }
    }
}
