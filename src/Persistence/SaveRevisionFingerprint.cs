using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DisposablePersonnel.Persistence
{
    // A fingerprint identifies one exact complete snapshot in the caller's
    // adapter format. It supplies no campaign or deployment lineage by itself.
    public static class SaveRevisionFingerprint
    {
        private static readonly byte[] Domain = Encoding.ASCII.GetBytes("DisposablePersonnel.SaveRevisionFingerprint");
        private const int FrameVersion = 1;
        private const int MaximumIdLength = 128;
        private const int BufferSize = 64 * 1024;

        // The caller supplies stable, independent streams positioned at the
        // start of their logical sections. This consumes bytes and leaves the
        // streams open even on error. Run on a persistence worker.
        public static string Compute(string formatId, IReadOnlyDictionary<string, Stream> sections,
            CancellationToken cancellation = default)
        {
            ValidateId(formatId, nameof(formatId));
            if (sections == null) throw new ArgumentNullException(nameof(sections));
            cancellation.ThrowIfCancellationRequested();
            var ordered = CaptureSections(sections, cancellation);
            var buffer = new byte[BufferSize];

            using (var revisionHash = SHA256.Create())
            using (var frame = new CryptoStream(Stream.Null, revisionHash, CryptoStreamMode.Write))
            using (var writer = new BinaryWriter(frame, Encoding.ASCII, leaveOpen: true))
            {
                // Domain, little-endian Int32 version, length-prefixed ASCII
                // format ID and Int32 section count. Each ordinally sorted
                // section then contributes ID, Int64 length and 32 digest bytes.
                writer.Write(Domain);
                writer.Write(FrameVersion);
                WriteId(writer, formatId);
                writer.Write(ordered.Count);
                foreach (var section in ordered)
                    WriteSection(writer, section, buffer, cancellation);

                cancellation.ThrowIfCancellationRequested();
                writer.Flush();
                frame.FlushFinalBlock();
                return BitConverter.ToString(revisionHash.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static List<Section> CaptureSections(IReadOnlyDictionary<string, Stream> sections,
            CancellationToken cancellation)
        {
            var captured = new List<Section>();
            var streams = new HashSet<Stream>(StreamIdentity.Instance);
            foreach (var entry in sections)
            {
                cancellation.ThrowIfCancellationRequested();
                ValidateId(entry.Key, nameof(sections));
                var content = entry.Value;
                if (content == null || !content.CanRead || !streams.Add(content))
                    throw new ArgumentException("Each section requires its own readable stream.", nameof(sections));
                long? length = null;
                if (content.CanSeek)
                {
                    if (content.Position != 0)
                        throw new ArgumentException("A seekable section must start at byte zero.", nameof(sections));
                    length = content.Length;
                    if (length < 0)
                        throw new ArgumentException("A section length must be nonnegative.", nameof(sections));
                }
                captured.Add(new Section(entry.Key, content, length));
            }
            if (captured.Count == 0)
                throw new ArgumentException("At least one section is required.", nameof(sections));
            captured.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));
            for (int i = 1; i < captured.Count; i++)
            {
                if (string.Equals(captured[i - 1].Id, captured[i].Id, StringComparison.Ordinal))
                    throw new ArgumentException("Section IDs must be unique.", nameof(sections));
            }
            return captured;
        }

        private static void WriteSection(BinaryWriter writer, Section section, byte[] buffer,
            CancellationToken cancellation)
        {
            var content = section.Content;
            if (section.Length.HasValue && (content.Position != 0 || content.Length != section.Length.Value))
                throw new IOException("The seekable section changed before it could be read.");

            using (var sectionHash = SHA256.Create())
            {
                long length = 0;
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int read = content.Read(buffer, 0, buffer.Length);
                    cancellation.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    if (read < 0 || read > buffer.Length)
                        throw new IOException("The section stream returned an invalid byte count.");
                    length = checked(length + read);
                    if (section.Length.HasValue && length > section.Length.Value)
                        throw new IOException("The seekable section grew while it was read.");
                    sectionHash.TransformBlock(buffer, 0, read, null, 0);
                }
                if (section.Length.HasValue && (length != section.Length.Value ||
                    content.Length != length || content.Position != length))
                    throw new IOException("The seekable section changed while it was read.");

                sectionHash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                WriteId(writer, section.Id);
                writer.Write(length);
                writer.Write(sectionHash.Hash);
            }
        }

        private static void WriteId(BinaryWriter writer, string id)
        {
            var bytes = Encoding.ASCII.GetBytes(id);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static void ValidateId(string id, string parameter)
        {
            if (string.IsNullOrEmpty(id) || id.Length > MaximumIdLength || !Alphanumeric(id[0]))
                throw new ArgumentException("Expected a logical ID of 1 to 128 ASCII characters.", parameter);
            foreach (char value in id)
            {
                if (!Alphanumeric(value) && value != '.' && value != '_' && value != '-')
                    throw new ArgumentException("Logical IDs contain only ASCII letters, digits, periods, underscores and hyphens.",
                        parameter);
            }
        }

        private static bool Alphanumeric(char value)
            => (value >= 'A' && value <= 'Z') || (value >= 'a' && value <= 'z') || (value >= '0' && value <= '9');

        private struct Section
        {
            internal readonly string Id;
            internal readonly Stream Content;
            internal readonly long? Length;

            internal Section(string id, Stream content, long? length)
            {
                Id = id;
                Content = content;
                Length = length;
            }
        }

        private sealed class StreamIdentity : IEqualityComparer<Stream>
        {
            internal static readonly StreamIdentity Instance = new StreamIdentity();
            public bool Equals(Stream left, Stream right) => ReferenceEquals(left, right);
            public int GetHashCode(Stream stream) => RuntimeHelpers.GetHashCode(stream);
        }
    }
}
