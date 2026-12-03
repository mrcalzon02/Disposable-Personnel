using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    // Local single-owner append-only registry. A frame is one changed-row batch.
    // The file contains personnel metadata, not credentials, raw chat or game saves.
    // No Unity references. Open/replay/read/write/dispose on the persistence worker.
    public sealed partial class PersonnelJournal : IDisposable
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("DPREG001");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false,true);
        public const long MaximumFileBytes = 128L * 1024 * 1024;
        private const int MaximumFrameBytes = 256 * 1024;
        private readonly Dictionary<string,PersonnelEntry> rows =
            new Dictionary<string,PersonnelEntry>(StringComparer.Ordinal);
        private readonly FileStream stream;
        private bool disposed, faulted;
        private long revision;
        public string ChannelId { get; }
        public string ProfileId { get; }
        public long RecoveredTailBytes { get; private set; }
        public int Count { get { EnsureUsable(); return rows.Count; } }
        public long Revision { get { EnsureUsable(); return revision; } }

        // Call only on the journal owner worker; returned index is immutable.
        public PersonnelReadIndex CreateReadIndex(ServiceRoleCatalog catalog)
        {
            EnsureUsable();
            if(catalog==null) throw new ArgumentNullException(nameof(catalog));
            return new PersonnelReadIndex(ChannelId,ProfileId,revision,rows.Values,catalog,preferenceRevisions,unregisteredRestrictions);
        }

        private PersonnelJournal(FileStream stream,string channelId,string profileId)
        {
            this.stream=stream; ChannelId=channelId; ProfileId=profileId;
        }

        public static PersonnelJournal Open(string trustedPath,string channelId,string profileId)
        {
            if (string.IsNullOrWhiteSpace(trustedPath)) throw new ArgumentException("Registry path required.");
            if (!ValidField(channelId,128) || !ValidField(profileId,128)) throw new ArgumentException("Registry scope required.");
            string path=Path.GetFullPath(trustedPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var file=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var journal=new PersonnelJournal(file,channelId,profileId);
            try { journal.Replay(file,true); return journal; }
            catch { file.Dispose(); throw; }
        }

        private void EnsureUsable()
        {
            if (disposed) throw new ObjectDisposedException(nameof(PersonnelJournal));
            if (faulted) throw new IOException("Registry requires reopen and reconciliation.");
        }

        internal static bool ValidScopeId(string value) => ValidField(value,128);

        private static bool ValidField(string value,int max)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length>max) return false;
            try { Utf8.GetByteCount(value); }
            catch (EncoderFallbackException) { return false; }
            foreach(char c in value)
                if(char.IsControl(c) || char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format ||
                    c=='<' || c=='>' || c=='[' || c==']') return false;
            return true;
        }

        private static byte[] Hash(byte[] data)
        {
            using(var sha=SHA256.Create()) return sha.ComputeHash(data);
        }

        private static bool EqualBytes(byte[] a,byte[] b)
        {
            if(a.Length!=b.Length) return false;
            int difference=0;
            for(int i=0;i<a.Length;i++) difference|=a[i]^b[i];
            return difference==0;
        }

        private byte[] Header()
        {
            using(var memory=new MemoryStream())
            {
                using(var writer=new BinaryWriter(memory,Utf8,true))
                {
                    writer.Write(ChannelId);
                    writer.Write(ProfileId);
                }
                byte[] scope=Hash(memory.ToArray());
                var header=new byte[Magic.Length+scope.Length];
                Buffer.BlockCopy(Magic,0,header,0,Magic.Length);
                Buffer.BlockCopy(scope,0,header,Magic.Length,scope.Length);
                return header;
            }
        }

        private static byte[] Exact(BinaryReader reader,int count)
        {
            var data=reader.ReadBytes(count);
            if(data.Length!=count) throw new InvalidDataException("Truncated registry data.");
            return data;
        }

        // Legacy migration reads the original file without repairing it.
        private void Replay(FileStream stream,bool repair)
        {
            if(stream.Length>MaximumFileBytes) throw new InvalidDataException("Registry exceeds configured resource limit.");
            byte[] expected=Header();
            if(stream.Length==0)
            {
                if(repair)
                {
                    stream.Write(expected,0,expected.Length);
                    stream.Flush(true);
                }
                return;
            }
            stream.Position=0;
            using(var reader=new BinaryReader(stream,Utf8,true))
            {
                if(!EqualBytes(Exact(reader,expected.Length),expected))
                    throw new InvalidDataException("Registry format or scope mismatch.");
                while(stream.Position<stream.Length)
                {
                    long start=stream.Position;
                    if(stream.Length-start<4) { RecoverIncompleteTail(stream,start,repair); break; }
                    int length=reader.ReadInt32();
                    if(length<4 || length>MaximumFrameBytes)
                        throw new InvalidDataException("Registry frame length invalid.");
                    if(stream.Length-stream.Position<(long)length+32) { RecoverIncompleteTail(stream,start,repair); break; }
                    byte[] payload=Exact(reader,length);
                    byte[] checksum=Exact(reader,32);
                    if(!EqualBytes(Hash(payload),checksum))
                        throw new InvalidDataException("Registry checksum mismatch.");
                    ReplayFrame(payload);
                    revision=checked(revision+1);
                }
            }
            stream.Position=stream.Length;
        }

        // Only a structurally incomplete final frame is discarded. A complete
        // malformed frame, bad checksum or wrong scope never gets overwritten.
        private void RecoverIncompleteTail(FileStream stream,long start,bool repair)
        {
            RecoveredTailBytes=stream.Length-start;
            if(!repair)return;
            stream.SetLength(start);
            stream.Position=start;
            stream.Flush(true);
        }

        private static void WriteField(BinaryWriter writer,string value)
        {
            var bytes=Utf8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadField(BinaryReader reader,int limit)
        {
            int length=reader.ReadInt32();
            if(length<1 || length>limit*4) throw new InvalidDataException("Invalid registry field length.");
            string value=Utf8.GetString(Exact(reader,length));
            if(!ValidField(value,limit)) throw new InvalidDataException("Invalid registry field.");
            return value;
        }

        private static bool ReadFlag(BinaryReader reader)
        {
            byte b=reader.ReadByte();
            if(b>1) throw new InvalidDataException("Invalid registry flag.");
            return b==1;
        }

        private List<PersonnelEntry> Decode(byte[] payload)
        {
            var decoded=new List<PersonnelEntry>();
            var seen=new HashSet<string>(StringComparer.Ordinal);
            using(var memory=new MemoryStream(payload,false))
            using(var reader=new BinaryReader(memory,Utf8))
            {
                int count=reader.ReadInt32();
                if(count<1 || count>AudienceRegistrationQueue.MaximumBatch)
                    throw new InvalidDataException("Invalid registry row count.");
                for(int i=0;i<count;i++)
                {
                    string id=ReadField(reader,128);
                    string alias=ReadField(reader,OfflineNames.MaximumAliasLength);
                    string role=ReadField(reader,128);
                    var source=(PersonnelSource)reader.ReadByte();
                    bool eligible=ReadFlag(reader);
                    bool tactical=ReadFlag(reader);
                    if(!Enum.IsDefined(typeof(PersonnelSource),source) || !seen.Add(id))
                        throw new InvalidDataException("Invalid registry identity.");
                    decoded.Add(new PersonnelEntry(ChannelId,id,alias,eligible,role,source,tactical));
                }
                if(memory.Position!=memory.Length) throw new InvalidDataException("Unexpected registry frame data.");
            }
            return decoded;
        }

        public PersonnelEntry Find(string viewerId)
        {
            EnsureUsable();
            PersonnelEntry result;
            return viewerId!=null && rows.TryGetValue(viewerId,out result)?result:null;
        }

        // Only admission metadata is handled here. Existing consent, retirement
        // and role preferences cannot be changed by a chatter import. Explicit
        // preference/consent transactions need a separate reliable command path.
        // The coordinator supplies authorized, validated candidates.
        public IReadOnlyList<RegistrationOutcome> ApplyBatch(IReadOnlyList<PersonnelEntry> candidates,
            ServiceRoleCatalog catalog,Random random)
        {
            EnsureUsable();
            if(candidates==null || candidates.Count>AudienceRegistrationQueue.MaximumBatch)
                throw new ArgumentException("Invalid batch.");
            if(catalog==null) throw new ArgumentNullException(nameof(catalog));
            if(random==null) throw new ArgumentNullException(nameof(random));
            var changed=new Dictionary<string,PersonnelEntry>(StringComparer.Ordinal);
            var outcomes=new List<RegistrationOutcome>(candidates.Count);
            foreach(var candidate in candidates)
            {
                if(candidate==null || candidate.ChannelId!=ChannelId || !candidate.Eligible ||
                    !ValidField(candidate.ViewerId,128) || !ValidField(candidate.Alias,OfflineNames.MaximumAliasLength))
                { outcomes.Add(RegistrationOutcome.Rejected); continue; }
                PersonnelEntry old;
                if(!changed.TryGetValue(candidate.ViewerId,out old)) rows.TryGetValue(candidate.ViewerId,out old);
                if(old!=null)
                {
                    if(!old.Eligible || old.Source!=candidate.Source)
                    { outcomes.Add(RegistrationOutcome.Rejected); continue; }
                    if(old.Alias==candidate.Alias)
                    { outcomes.Add(RegistrationOutcome.Unchanged); continue; }
                    changed[candidate.ViewerId]=new PersonnelEntry(ChannelId,old.ViewerId,candidate.Alias,
                        old.Eligible,old.ServiceRoleId,old.Source,old.TacticalAllowed);
                    outcomes.Add(RegistrationOutcome.Updated);
                    continue;
                }
                var restriction=UnregisteredParticipation(candidate.ViewerId);
                if(restriction==ParticipationMode.Retired)
                { outcomes.Add(RegistrationOutcome.Rejected); continue; }
                bool tacticalAllowed=candidate.TacticalAllowed&&restriction!=ParticipationMode.CrewOnly;
                string role=catalog.DrawInitial(random,tacticalAllowed).Id;
                if(!ValidField(role,128)) throw new InvalidDataException("Invalid catalog role.");
                changed[candidate.ViewerId]=new PersonnelEntry(ChannelId,candidate.ViewerId,candidate.Alias,
                    candidate.Eligible,role,candidate.Source,tacticalAllowed);
                outcomes.Add(RegistrationOutcome.Created);
            }
            if(changed.Count>0) Append(changed);
            return outcomes.AsReadOnly();
        }

        private void Append(Dictionary<string,PersonnelEntry> changed)
        {
            if(database!=null)
            {
                CommitDatabase(() =>
                {
                    foreach(var row in changed.Values) WritePerson(row, PreferenceRevision(row.ViewerId));
                });
            }
            else AppendRegistrationFrame(changed);
            foreach(var row in changed.Values)
            {
                rows[row.ViewerId]=row;
                unregisteredRestrictions.Remove(row.ViewerId);
            }
            revision=checked(revision+1);
        }

        private void AppendRegistrationFrame(Dictionary<string,PersonnelEntry> changed)
        {
            byte[] payload;
            using(var memory=new MemoryStream())
            {
                using(var writer=new BinaryWriter(memory,Utf8,true))
                {
                    writer.Write(changed.Count);
                    foreach(var row in changed.Values)
                    {
                        WriteField(writer,row.ViewerId);
                        WriteField(writer,row.Alias);
                        WriteField(writer,row.ServiceRoleId);
                        writer.Write((byte)row.Source);
                        writer.Write((byte)(row.Eligible?1:0));
                        writer.Write((byte)(row.TacticalAllowed?1:0));
                    }
                }
                payload=memory.ToArray();
            }
            AppendFrame(payload);
        }

        private void AppendFrame(byte[] payload)
        {
            if(payload.Length>MaximumFrameBytes || stream.Length+4L+payload.Length+32>MaximumFileBytes)
                throw new IOException("Registry resource limit reached.");
            byte[] checksum=Hash(payload);
            try
            {
                stream.Position=stream.Length;
                using(var writer=new BinaryWriter(stream,Utf8,true))
                {
                    writer.Write(payload.Length);
                    writer.Write(payload);
                    writer.Write(checksum);
                    writer.Flush();
                }
                stream.Flush(true);
            }
            catch
            {
                faulted=true; // reopen before any further write; do not blindly retry
                throw;
            }
        }

        public void Dispose()
        {
            if(disposed) return;
            disposed=true;
            try { database?.Dispose(); }
            finally { stream?.Dispose(); }
        }
    }
}
