using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DisposablePersonnel.Persistence
{
    // Resolving a location does no I/O. The worker opens each store on demand.
    public sealed class PersonnelDatabaseFiles
    {
        public string ChannelId { get; }
        public string ProfileId { get; }
        public string DirectoryPath { get; }
        public string PersonnelPath => Path.Combine(DirectoryPath, "personnel.sqlite3");
        public string OperationsPath => Path.Combine(DirectoryPath, "operations.sqlite3");
        public string AnalyticsPath => Path.Combine(DirectoryPath, "analytics.sqlite3");

        private PersonnelDatabaseFiles(string applicationData, string channelId, string profileId)
        {
            if (string.IsNullOrWhiteSpace(applicationData) || !Path.IsPathRooted(applicationData))
                throw new ArgumentException("An absolute application data directory is required.", nameof(applicationData));
            ValidateScope(channelId, nameof(channelId));
            ValidateScope(profileId, nameof(profileId));
            ChannelId = channelId;
            ProfileId = profileId;
            DirectoryPath = Path.Combine(Path.GetFullPath(applicationData), "DisposablePersonnel", "databases",
                HashPair(channelId, profileId));
        }

        public static PersonnelDatabaseFiles ForProfile(string channelId, string profileId)
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(root))
                throw new InvalidOperationException("Local application data directory unavailable.");
            return new PersonnelDatabaseFiles(root, channelId, profileId);
        }

        // For portable hosts with a dedicated application data root and isolated fixtures.
        public static PersonnelDatabaseFiles InApplicationData(string applicationData, string channelId, string profileId)
            => new PersonnelDatabaseFiles(applicationData, channelId, profileId);

        private static void ValidateScope(string value, string name)
        {
            if (!PersonnelJournal.ValidScopeId(value))
                throw new ArgumentException("Invalid personnel database scope.", name);
        }

        internal static string HashPair(string first, string second)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true), true))
            using (var sha = SHA256.Create())
            {
                writer.Write(first);
                writer.Write(second);
                writer.Flush();
                buffer.Position = 0;
                return BitConverter.ToString(sha.ComputeHash(buffer)).Replace("-", "").ToLowerInvariant();
            }
        }

        public PersonnelJournal OpenPersonnel(string legacyJournalPath = null)
            => PersonnelJournal.OpenDatabase(PersonnelPath, ChannelId, ProfileId, legacyJournalPath);

        public PersonnelCareers OpenCareers() => new PersonnelCareers(PersonnelPath, ChannelId, ProfileId);

        public OperationsDatabase OpenOperations() => new OperationsDatabase(OperationsPath, ChannelId, ProfileId);

        public AnalyticsDatabase OpenAnalytics() => new AnalyticsDatabase(AnalyticsPath, ChannelId, ProfileId);
    }
}
