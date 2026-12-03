using System;
using System.Collections.Generic;
using System.IO;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum PreferenceAction
    {
        ChooseCrew, Retire, Reenlist, AllowTactical, DisallowTactical, SetOfflineRole, VerifiedTransfer,
        CrewOnly, RetireAll, ResumeCrew
    }

    public enum PreferenceOutcome { Applied, Duplicate, Conflict, Rejected, Stale, ReconciliationRequired }

    // Constructed only by an authorized coordinator, never directly from a chat
    // payload. Paid commands carry an independently verified provider receipt.
    public sealed class PreferenceCommand
    {
        public string ChannelId { get; }
        public string ProfileId { get; }
        public string ViewerId { get; }
        public string OperationId { get; }
        public long ExpectedRevision { get; }
        public PreferenceAction Action { get; }
        public string RoleId { get; }
        public string Provider { get; }
        public string ProviderReceiptId { get; }
        public int QuotedCredits { get; }
        public int VerifiedCredits { get; }
        // Revision-independent self-restrictions; an authenticated user's safety
        // request must also work before their first registration commits.
        public bool IsParticipationControl => Action==PreferenceAction.CrewOnly||
            Action==PreferenceAction.RetireAll||Action==PreferenceAction.ResumeCrew;
        public PreferenceCommand(string channelId,string profileId,string viewerId,string operationId,
            long expectedRevision,PreferenceAction action,string roleId=null,string provider=null,
            string providerReceiptId=null,int quotedCredits=0,int verifiedCredits=0)
        {
            ChannelId=channelId;ProfileId=profileId;ViewerId=viewerId;OperationId=operationId;
            ExpectedRevision=expectedRevision;Action=action;RoleId=roleId;Provider=provider;
            ProviderReceiptId=providerReceiptId;QuotedCredits=quotedCredits;VerifiedCredits=verifiedCredits;
        }

        internal bool Same(PreferenceCommand other) =>
            ChannelId==other.ChannelId&&ProfileId==other.ProfileId&&ViewerId==other.ViewerId&&
            OperationId==other.OperationId&&ExpectedRevision==other.ExpectedRevision&&Action==other.Action&&
            RoleId==other.RoleId&&Provider==other.Provider&&ProviderReceiptId==other.ProviderReceiptId&&
            QuotedCredits==other.QuotedCredits&&VerifiedCredits==other.VerifiedCredits;
    }

    public sealed class PersonnelPreferenceSnapshot
    {
        public PersonnelEntry Person { get; }
        public long Revision { get; }
        internal PersonnelPreferenceSnapshot(PersonnelEntry person,long revision)
        { Person=person; Revision=revision; }
    }

    public sealed partial class PersonnelJournal
    {
        // Legacy registration frames establish preference revision 1. Alias
        // changes do not alter preference revisions or invalidate role quotes.
        private readonly Dictionary<string,long> preferenceRevisions=new Dictionary<string,long>(StringComparer.Ordinal);
        private readonly Dictionary<string,PreferenceCommand> preferenceReceipts=
            new Dictionary<string,PreferenceCommand>(StringComparer.Ordinal);
        private readonly Dictionary<string,PreferenceCommand> transferReceipts=
            new Dictionary<string,PreferenceCommand>(StringComparer.Ordinal);

        // A private ID-only marker, not a registered or spawnable character.
        private readonly Dictionary<string,ParticipationMode> unregisteredRestrictions=
            new Dictionary<string,ParticipationMode>(StringComparer.Ordinal);

        private ParticipationMode UnregisteredParticipation(string viewerId)
        {
            ParticipationMode mode;
            return unregisteredRestrictions.TryGetValue(viewerId,out mode)?mode:ParticipationMode.Automatic;
        }

        public ParticipationMode ParticipationFor(string viewerId)
        {
            EnsureUsable();
            if(string.IsNullOrWhiteSpace(viewerId))return ParticipationMode.Retired;
            var person=Find(viewerId);
            return person==null?UnregisteredParticipation(viewerId):ParticipationPolicy.ModeOf(person);
        }

        private long PreferenceRevision(string viewerId)
        {
            long value;
            return preferenceRevisions.TryGetValue(viewerId,out value)?value:1;
        }

        public PersonnelPreferenceSnapshot FindPreference(string viewerId)
        {
            var person=Find(viewerId);
            return person==null?null:new PersonnelPreferenceSnapshot(person,PreferenceRevision(viewerId));
        }

        private bool ValidPreference(PreferenceCommand command)
        {
            if(command==null||command.ChannelId!=ChannelId||command.ProfileId!=ProfileId||
                !ValidField(command.ViewerId,128)||!ValidField(command.OperationId,128)||
                command.ExpectedRevision==long.MaxValue||
                !Enum.IsDefined(typeof(PreferenceAction),command.Action))return false;
            if(command.IsParticipationControl)
            {
                if(command.ExpectedRevision!=0||command.ViewerId.StartsWith(OfflineNames.IdPrefix,StringComparison.OrdinalIgnoreCase))return false;
            }
            else if(command.ExpectedRevision<1)return false;
            bool paid=command.Action==PreferenceAction.VerifiedTransfer;
            bool hasTarget=paid||command.Action==PreferenceAction.SetOfflineRole;
            if(hasTarget?!ValidField(command.RoleId,128):command.RoleId!=null)return false;
            if(paid)
                return ValidField(command.Provider,64)&&ValidField(command.ProviderReceiptId,128)&&
                    command.RoleId!=ServiceRole.CrewId&&command.QuotedCredits>0&&
                    command.VerifiedCredits==command.QuotedCredits;
            return command.Provider==null&&command.ProviderReceiptId==null&&
                command.QuotedCredits==0&&command.VerifiedCredits==0;
        }

        private static string TransferKey(PreferenceCommand command) =>
            command.Provider.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)+
            ":"+command.Provider+command.ProviderReceiptId;

        private PreferenceOutcome EvaluatePreference(PreferenceCommand command,ServiceRoleCatalog catalog,
            bool replay,out PersonnelEntry next)
        {
            next=null;
            if(!ValidPreference(command))return PreferenceOutcome.Rejected;
            PreferenceCommand existing;
            if(preferenceReceipts.TryGetValue(command.OperationId,out existing))
                return existing.Same(command)?PreferenceOutcome.Duplicate:PreferenceOutcome.Conflict;
            bool paid=command.Action==PreferenceAction.VerifiedTransfer;
            if(paid&&transferReceipts.TryGetValue(TransferKey(command),out existing))
                return existing.Same(command)?PreferenceOutcome.Duplicate:PreferenceOutcome.Conflict;
            PersonnelEntry old;
            if(command.IsParticipationControl)
            {
                rows.TryGetValue(command.ViewerId,out old);
                if(old!=null&&old.Source!=PersonnelSource.Twitch)return PreferenceOutcome.Rejected;
                var mode=old==null?UnregisteredParticipation(command.ViewerId):ParticipationPolicy.ModeOf(old);
                if(command.Action==PreferenceAction.ResumeCrew&&mode!=ParticipationMode.Retired)
                    return PreferenceOutcome.Rejected;
                if(old!=null)
                {
                    bool restrictedEligible=command.Action==PreferenceAction.RetireAll?false:
                        command.Action==PreferenceAction.ResumeCrew?true:old.Eligible;
                    string restrictedRole=command.Action==PreferenceAction.RetireAll?old.ServiceRoleId:ServiceRole.CrewId;
                    next=new PersonnelEntry(ChannelId,old.ViewerId,old.Alias,restrictedEligible,restrictedRole,old.Source,false);
                }
                return PreferenceOutcome.Applied;
            }
            if(!rows.TryGetValue(command.ViewerId,out old))
                return paid?PreferenceOutcome.ReconciliationRequired:PreferenceOutcome.Rejected;
            if(PreferenceRevision(command.ViewerId)!=command.ExpectedRevision)
                return paid?PreferenceOutcome.ReconciliationRequired:PreferenceOutcome.Stale;

            bool eligible=old.Eligible,tactical=old.TacticalAllowed;
            string role=old.ServiceRoleId;
            switch(command.Action)
            {
                case PreferenceAction.ChooseCrew:
                    role=ServiceRole.CrewId; break;
                case PreferenceAction.Retire:
                    eligible=false;tactical=false;break;
                case PreferenceAction.Reenlist:
                    if(eligible)return PreferenceOutcome.Rejected;
                    // Explicit authorized re-enlistment is noncombat until a
                    // separate consent command. Does not override provider bans.
                    eligible=true;tactical=false;break;
                case PreferenceAction.AllowTactical:
                    if(!eligible)return PreferenceOutcome.Rejected;
                    tactical=true;break;
                case PreferenceAction.DisallowTactical:
                    tactical=false;break;
                case PreferenceAction.SetOfflineRole:
                    if(!eligible||old.Source!=PersonnelSource.Offline||
                        (!tactical&&command.RoleId!=ServiceRole.CrewId))return PreferenceOutcome.Rejected;
                    if(!replay&&(catalog==null||catalog.Find(command.RoleId)==null||
                        !catalog.Find(command.RoleId).Available))return PreferenceOutcome.Rejected;
                    role=command.RoleId;break;
                case PreferenceAction.VerifiedTransfer:
                    if(!eligible||!tactical||old.Source!=PersonnelSource.Twitch||role==command.RoleId)
                        return PreferenceOutcome.ReconciliationRequired;
                    if(!replay&&(catalog==null||catalog.Find(command.RoleId)==null||
                        !catalog.Find(command.RoleId).Available))return PreferenceOutcome.ReconciliationRequired;
                    role=command.RoleId;break;
                default: return PreferenceOutcome.Rejected;
            }
            next=new PersonnelEntry(ChannelId,old.ViewerId,old.Alias,eligible,role,old.Source,tactical);
            return PreferenceOutcome.Applied;
        }

        private void AcceptPreference(PreferenceCommand command,PersonnelEntry next)
        {
            long priorRevision=PreferenceRevision(command.ViewerId);
            if(next==null)
            {
                unregisteredRestrictions[command.ViewerId]=PendingMode(command);
            }
            else
            {
                rows[command.ViewerId]=next;
                unregisteredRestrictions.Remove(command.ViewerId);
            }
            preferenceRevisions[command.ViewerId]=checked(priorRevision+1);
            preferenceReceipts.Add(command.OperationId,command);
            if(command.Action==PreferenceAction.VerifiedTransfer)
                transferReceipts.Add(TransferKey(command),command);
        }

        private ParticipationMode PendingMode(PreferenceCommand command)
        {
            return command.Action==PreferenceAction.RetireAll ||
                (command.Action==PreferenceAction.CrewOnly && UnregisteredParticipation(command.ViewerId)==ParticipationMode.Retired)
                ? ParticipationMode.Retired : ParticipationMode.CrewOnly;
        }

        // Journal owner only. No remote debit, provider validation, callback or
        // retry is performed here. A paid stale/invalid state is reconciliation,
        // never another charge. Only successfully committed operations are receipts.
        public PreferenceOutcome ApplyPreference(PreferenceCommand command,ServiceRoleCatalog catalog=null)
        {
            EnsureUsable();
            PersonnelEntry next;
            var result=EvaluatePreference(command,catalog,false,out next);
            if(result!=PreferenceOutcome.Applied)return result;
            if(database!=null)
            {
                long version=checked(PreferenceRevision(command.ViewerId)+1);
                CommitDatabase(() =>
                {
                    if(next!=null) WritePerson(next,version);
                    else WriteRestriction(command.ViewerId,PendingMode(command),version);
                    WriteReceipt(command);
                });
            }
            else AppendPreferenceFrame(command);
            AcceptPreference(command,next);
            revision=checked(revision+1);
            return PreferenceOutcome.Applied;
        }

        private void AppendPreferenceFrame(PreferenceCommand command)
        {
            byte[] payload;
            using(var memory=new MemoryStream())
            {
                using(var writer=new BinaryWriter(memory,Utf8,true))
                {
                    // Positive counts are original registration frames. Zero
                    // identifies an extended preference transaction frame.
                    writer.Write(0);
                    writer.Write((byte)1);
                    writer.Write((byte)command.Action);
                    WriteField(writer,command.ViewerId);
                    WriteField(writer,command.OperationId);
                    writer.Write(command.ExpectedRevision);
                    WriteOptional(writer,command.RoleId);
                    WriteOptional(writer,command.Provider);
                    WriteOptional(writer,command.ProviderReceiptId);
                    writer.Write(command.QuotedCredits);
                    writer.Write(command.VerifiedCredits);
                }
                payload=memory.ToArray();
            }
            AppendFrame(payload);
        }

        private static void WriteOptional(BinaryWriter writer,string value)
        {
            writer.Write((byte)(value==null?0:1));
            if(value!=null)WriteField(writer,value);
        }
        private static string ReadOptional(BinaryReader reader,int max) =>
            ReadFlag(reader)?ReadField(reader,max):null;

        private void ReplayFrame(byte[] payload)
        {
            using(var memory=new MemoryStream(payload,false))
            using(var reader=new BinaryReader(memory,Utf8))
            {
                int kind=reader.ReadInt32();
                if(kind!=0)
                {
                    foreach(var row in Decode(payload))
                    {
                        PersonnelEntry old;
                        if(rows.TryGetValue(row.ViewerId,out old)&&
                            (old.ServiceRoleId!=row.ServiceRoleId||old.Source!=row.Source||
                             old.Eligible!=row.Eligible||old.TacticalAllowed!=row.TacticalAllowed))
                            throw new InvalidDataException("Registration frame changes authoritative preference.");
                        var restriction=UnregisteredParticipation(row.ViewerId);
                        if(restriction==ParticipationMode.Retired||
                            (restriction==ParticipationMode.CrewOnly&&
                             (!row.Eligible||row.TacticalAllowed||row.ServiceRoleId!=ServiceRole.CrewId)))
                            throw new InvalidDataException("Registration violates participation restriction.");
                        rows[row.ViewerId]=row;
                        unregisteredRestrictions.Remove(row.ViewerId);
                    }
                    return;
                }
                if(reader.ReadByte()!=1)throw new InvalidDataException("Unknown preference frame version.");
                var action=(PreferenceAction)reader.ReadByte();
                var command=new PreferenceCommand(ChannelId,ProfileId,ReadField(reader,128),ReadField(reader,128),
                    reader.ReadInt64(),action,ReadOptional(reader,128),ReadOptional(reader,64),
                    ReadOptional(reader,128),reader.ReadInt32(),reader.ReadInt32());
                PersonnelEntry next;
                // Historical catalog availability may have changed; replay the
                // already committed choice without consulting a new game version.
                if(memory.Position!=memory.Length||
                    EvaluatePreference(command,null,true,out next)!=PreferenceOutcome.Applied)
                    throw new InvalidDataException("Invalid preference transaction.");
                AcceptPreference(command,next);
            }
        }
    }
}
