using System;
using System.Text.Json;
using DisposablePersonnel.Core;

internal static class NativeRaidEnvelopeTests
{
    internal static void Run()
    {
        var campaign = Guid.NewGuid();
        var raid = RaidIdentityMarker.CreateFresh(campaign);
        const string original = "{\"SaveVersion\":7,\"Components\":[{\"Name\":\"native\",\"Value\":\"unmodified\"}]}";
        string marker = raid.Encode();
        string stamped = NativeRaidEnvelope.Stamp(original, marker);
        Check(stamped != null && NativeRaidEnvelope.Read(stamped) == marker, "Raid envelope round trip.");
        using (var native = JsonDocument.Parse(original))
        using (var marked = JsonDocument.Parse(stamped))
        {
            Check(marked.RootElement.GetProperty(RaidIdentityMarker.StorageKey).GetString() == marker,
                "Marker is not an independent root member.");
            foreach (var property in native.RootElement.EnumerateObject())
                Check(marked.RootElement.GetProperty(property.Name).GetRawText() == property.Value.GetRawText(),
                    "An existing native field changed.");
        }
        Check(NativeRaidEnvelope.Read(original) == null && NativeRaidEnvelope.Stamp(stamped, marker) == null,
            "Legacy or already marked save accepted incorrectly.");
        Check(NativeRaidEnvelope.Stamp("{\"Other\":0}", marker) == null &&
            NativeRaidEnvelope.Stamp(original, "bogus") == null &&
            NativeRaidEnvelope.Stamp(original + "\n", marker) == null, "Noncanonical serializer input accepted.");
        string campaignMarker = NativeRaidEnvelope.Campaign(campaign);
        string session = NativeRaidEnvelope.Stamp(original, campaignMarker);
        Check(NativeRaidEnvelope.TryCampaign(NativeRaidEnvelope.Read(session), out var decoded) && decoded == campaign,
            "Campaign-only marker round trip.");
        Check(RaidIdentityMarker.Match(NativeRaidEnvelope.Read(session), marker) == null,
            "Space campaign marker authorized a dungeon assignment.");
        var other = RaidIdentityMarker.CreateFresh(campaign);
        Check(RaidIdentityMarker.Match(NativeRaidEnvelope.Read(stamped),
            NativeRaidEnvelope.Read(NativeRaidEnvelope.Stamp(original, other.Encode()))) == null,
            "Different active floor markers matched.");
        string duplicate = stamped.Insert(stamped.Length - 1, ",\"" + RaidIdentityMarker.StorageKey + "\":\"" + other.Encode() + "\"");
        Check(NativeRaidEnvelope.Read(duplicate) == null && NativeRaidEnvelope.Read(stamped.Replace("SaveVersion", "WrongVersion")) == null,
            "Duplicate marker or unexpected native root accepted.");
        Check(NativeRaidEnvelope.Read(stamped.Substring(0, stamped.Length - 1)) == null,
            "Truncated save accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
