using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace DisposablePersonnel.Persistence
{
    public enum SaveCaptureMode { Save, Load }
    public enum CapturedSaveSection { Session, Metadata, Header, Space, Dungeon }

    // Collects one native attempt on its calling thread. Only the active sections
    // are observed here. This capture cannot establish a complete save or lineage.
    public sealed class SaveRevisionCapture
    {
        public const int MaximumCaptureBytes = 8 * 1024 * 1024;
        private const int RequiredSections = 3;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly SaveCaptureMode mode;
        private Dictionary<CapturedSaveSection, SaveRevisionCandidate.Part> parts =
            new Dictionary<CapturedSaveSection, SaveRevisionCandidate.Part>(RequiredSections);
        private int capturedSlot, reservedBytes;
        private bool capturedAutosave;

        public SaveRevisionCapture(SaveCaptureMode mode)
        {
            if (mode != SaveCaptureMode.Save && mode != SaveCaptureMode.Load)
                throw new ArgumentOutOfRangeException(nameof(mode));
            this.mode = mode;
        }

        public void AddBinary(CapturedSaveSection section, int slot, bool autosave, byte[] content)
        {
            if (section == CapturedSaveSection.Header || content == null || !CanAdd(section, slot, autosave, content.Length))
            {
                Reject();
                return;
            }
            Add(section, slot, autosave, content.Length, new SaveRevisionCandidate.Part((byte[])content.Clone()));
        }

        public void AddText(CapturedSaveSection section, int slot, bool autosave, string content)
        {
            if (section == CapturedSaveSection.Metadata || content == null || content.Length > MaximumCaptureBytes / 2 ||
                !CanAdd(section, slot, autosave, content.Length * 2) || string.IsNullOrWhiteSpace(content))
            {
                Reject();
                return;
            }

            // Bound the retained UTF-16 and the logical UTF-8 size without
            // allocating an encoded copy on the game thread.
            int size;
            try { size = Math.Max(content.Length * 2, Utf8.GetByteCount(content)); }
            catch (EncoderFallbackException) { Reject(); return; }
            if (size > MaximumCaptureBytes - reservedBytes)
            {
                Reject();
                return;
            }
            Add(section, slot, autosave, size, new SaveRevisionCandidate.Part(content));
        }

        public void Reject() { parts = null; }

        public SaveRevisionCandidate Seal(bool nativeCallSucceeded)
        {
            var captured = parts;
            parts = null;
            return nativeCallSucceeded && captured?.Count == RequiredSections ? new SaveRevisionCandidate(captured) : null;
        }

        private bool CanAdd(CapturedSaveSection section, int slot, bool autosave, int size)
        {
            if (parts == null || parts.Count >= RequiredSections || slot < 0 || size <= 0 ||
                size > MaximumCaptureBytes - reservedBytes) return false;
            if (parts.Count > 0 && (slot != capturedSlot || autosave != capturedAutosave)) return false;

            // Saves write body, header, session. Loads observe the reverse order.
            int position = mode == SaveCaptureMode.Save ? parts.Count : RequiredSections - 1 - parts.Count;
            switch (position)
            {
                case 0: return section == CapturedSaveSection.Space || section == CapturedSaveSection.Dungeon;
                case 1: return section == CapturedSaveSection.Metadata || section == CapturedSaveSection.Header;
                case 2: return section == CapturedSaveSection.Session;
                default: return false;
            }
        }

        private void Add(CapturedSaveSection section, int slot, bool autosave, int size, SaveRevisionCandidate.Part part)
        {
            capturedSlot = slot;
            capturedAutosave = autosave;
            reservedBytes += size;
            parts.Add(section, part);
        }
    }

    // Owns immutable observations from a sealed attempt. A matching fingerprint
    // is diagnostic evidence until the adapter independently verifies the save.
    public sealed class SaveRevisionCandidate
    {
        private const string Format = "quasimorph-active-save-capture-v1";
        private readonly IReadOnlyDictionary<CapturedSaveSection, Part> parts;

        internal SaveRevisionCandidate(Dictionary<CapturedSaveSection, Part> parts) { this.parts = parts; }

        // Run on a worker. Slot and manual/autosave family are checked during
        // capture and are not evidence of a different set of observed bytes.
        public string ComputeFingerprint(CancellationToken cancellation = default)
        {
            var sections = new Dictionary<string, Stream>(parts.Count, StringComparer.Ordinal);
            try
            {
                foreach (var part in parts)
                {
                    cancellation.ThrowIfCancellationRequested();
                    sections.Add(LogicalName(part.Key), part.Value.OpenStream());
                }
                return SaveRevisionFingerprint.Compute(Format, sections, cancellation);
            }
            finally { foreach (var stream in sections.Values) stream.Dispose(); }
        }

        private static string LogicalName(CapturedSaveSection section)
        {
            switch (section)
            {
                case CapturedSaveSection.Session: return "session";
                case CapturedSaveSection.Metadata: return "metadata";
                case CapturedSaveSection.Header: return "header";
                case CapturedSaveSection.Space: return "space";
                case CapturedSaveSection.Dungeon: return "dungeon";
                default: throw new ArgumentOutOfRangeException(nameof(section));
            }
        }

        internal readonly struct Part
        {
            private readonly byte[] binary;
            private readonly string text;

            internal Part(byte[] binary) { this.binary = binary; text = null; }
            internal Part(string text) { this.text = text; binary = null; }

            internal Stream OpenStream() => text == null ? (Stream)new MemoryStream(binary, false) : new Utf8ReadStream(text);
        }

        private sealed class Utf8ReadStream : Stream
        {
            private const int ChunkCharacters = 4096;
            private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
            private readonly byte[] encoded = new byte[ChunkCharacters * 3];
            private readonly string text;
            private int nextCharacter, chunkOffset, chunkLength;

            internal Utf8ReadStream(string text) { this.text = text; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
                if (count == 0) return 0;
                if (chunkOffset == chunkLength)
                {
                    if (nextCharacter == text.Length) return 0;
                    int characters = Math.Min(ChunkCharacters, text.Length - nextCharacter);
                    if (char.IsHighSurrogate(text[nextCharacter + characters - 1])) characters--;
                    chunkLength = Utf8.GetBytes(text, nextCharacter, characters, encoded, 0);
                    nextCharacter += characters;
                    chunkOffset = 0;
                }
                int length = Math.Min(count, chunkLength - chunkOffset);
                Buffer.BlockCopy(encoded, chunkOffset, buffer, offset, length);
                chunkOffset += length;
                return length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
