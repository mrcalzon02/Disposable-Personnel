using System;
using System.IO;
using System.Text;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public static class AmbienceDialogueFile
    {
        // This reads a trusted local configuration path on the caller's worker.
        // A missing file uses defaults. An empty file is parsed as empty.
        public static AmbienceCatalog Read(string path, out bool usesDefaults)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Dialogue file path required.", nameof(path));
            usesDefaults = false;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > 4L * AmbienceCatalog.MaximumCharacters + 3)
                        throw new InvalidDataException("Dialogue file exceeds its byte limit.");
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 4096))
                    {
                        var content = new StringBuilder();
                        var buffer = new char[4096];
                        int count;
                        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (content.Length + count > AmbienceCatalog.MaximumCharacters)
                                throw new InvalidDataException("Dialogue file exceeds its character limit.");
                            content.Append(buffer, 0, count);
                        }
                        return AmbienceCatalog.Parse(content.ToString());
                    }
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            usesDefaults = true;
            return AmbienceCatalog.Default();
        }
    }
}
