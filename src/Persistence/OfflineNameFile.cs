using System;
using System.IO;
using System.Text;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    // Call on the import worker with a trusted mod-owned configuration path.
    // Does not rewrite files or retire missing names. That requires an explicit
    // authoritative roster reconciliation transaction.
    public static class OfflineNameFile
    {
        public static OfflineImport Read(string trustedPath,string channelId,bool allowTactical)
        {
            if(string.IsNullOrWhiteSpace(trustedPath)) throw new ArgumentException("Name file path required.");
            try
            {
                using(var stream=new FileStream(trustedPath,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    if(stream.Length>4L*OfflineNames.MaximumCharacters+3)
                        throw new InvalidDataException("Name file exceeds byte limit.");
                    using(var reader=new StreamReader(stream,new UTF8Encoding(false,true),false,4096))
                    {
                        var content=new StringBuilder();
                        var buffer=new char[4096];
                        int count;
                        while((count=reader.Read(buffer,0,buffer.Length))>0)
                        {
                            if(content.Length+count>OfflineNames.MaximumCharacters)
                                throw new InvalidDataException("Name file exceeds character limit.");
                            content.Append(buffer,0,count);
                        }
                        return OfflineNames.Parse(channelId,content.ToString(),allowTactical);
                    }
                }
            }
            catch(FileNotFoundException) { return OfflineNames.Parse(channelId,"",allowTactical); }
            catch(DirectoryNotFoundException) { return OfflineNames.Parse(channelId,"",allowTactical); }
        }
    }
}
