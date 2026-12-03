using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DisposablePersonnel.Providers
{
    // The account service owns one vault slot per local profile and Twitch app.
    // These synchronous operations run on its worker, outside the game thread.
    public interface ITwitchCredentialVault
    {
        TwitchSavedAuthorization Load();
        void Replace(TwitchAccessSession session);
        void Delete();
    }

    public sealed class TwitchCredentialVaultException : Exception
    {
        public string Code { get; }
        internal TwitchCredentialVaultException(string code) : base(code) { Code = code; }
    }

    // Only a TwitchApi for the stored client can exchange this opaque grant.
    public sealed class TwitchSavedAuthorization
    {
        private readonly string clientId;
        private Func<TwitchApi, CancellationToken, Task<TwitchAccessSession>> redeem;
        public string UserId { get; }

        private TwitchSavedAuthorization(string clientId, string userId,
            Func<TwitchApi, CancellationToken, Task<TwitchAccessSession>> redeem)
        {
            this.clientId = clientId;
            UserId = userId;
            this.redeem = redeem;
        }

        public static TwitchSavedAuthorization FromSession(TwitchAccessSession session)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            return new TwitchSavedAuthorization(session.ClientId, session.UserId,
                (api, cancellation) => api.RefreshAsync(session, cancellation));
        }

        internal static TwitchSavedAuthorization FromVault(string clientId, string userId, string refreshToken)
        {
            return new TwitchSavedAuthorization(clientId, userId,
                (api, cancellation) => api.RefreshSavedAsync(userId, refreshToken, cancellation));
        }

        public Task<TwitchAccessSession> RestoreAsync(TwitchApi api, CancellationToken cancellation)
        {
            if (api == null || api.ClientId != clientId)
                throw new ArgumentException("Twitch client does not own this credential.", nameof(api));
            cancellation.ThrowIfCancellationRequested();
            var exchange = Interlocked.Exchange(ref redeem, null);
            if (exchange == null) throw new TwitchApiException("reauthorization-required");
            return exchange(api, cancellation);
        }
    }

    public sealed class WindowsTwitchCredentialVault : ITwitchCredentialVault
    {
        private const uint GenericCredential = 1;
        private const uint PersistOnThisComputer = 2;
        private const int NotFound = 1168;
        private const int MaximumBlobBytes = 2560;
        private const byte FormatVersion = 1;
        private readonly string clientId;
        private readonly string target;

        public WindowsTwitchCredentialVault(string clientId, string profileId)
        {
            if (!TwitchApi.Identifier(clientId, 128))
                throw new ArgumentException("Twitch client ID required.", nameof(clientId));
            if (string.IsNullOrWhiteSpace(profileId) || profileId.Length > 128)
                throw new ArgumentException("Profile ID required.", nameof(profileId));
            this.clientId = clientId;
            // Windows target names are case insensitive. Hash the exact scope with
            // an unambiguous separator so differently cased profiles stay separate.
            using (var hash = SHA256.Create())
            {
                byte[] bytes = Encoding.UTF8.GetBytes(clientId + "\0" + profileId);
                target = "DisposablePersonnel/Twitch/v1/" + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
            }
        }

        public TwitchSavedAuthorization Load()
        {
            return OnWindows(() =>
            {
                IntPtr credentialPointer;
                if (!CredReadW(target, GenericCredential, 0, out credentialPointer))
                {
                    if (Marshal.GetLastWin32Error() == NotFound) return null;
                    throw new TwitchCredentialVaultException("credential-read-failed");
                }

                try
                {
                    var credential = Marshal.PtrToStructure<Credential>(credentialPointer);
                    if (credential.BlobSize < 4 || credential.BlobSize > MaximumBlobBytes ||
                        credential.Blob == IntPtr.Zero)
                        throw new TwitchCredentialVaultException("credential-invalid");
                    var bytes = new byte[credential.BlobSize];
                    try
                    {
                        Marshal.Copy(credential.Blob, bytes, 0, bytes.Length);
                        // Version byte, account ID, NUL, printable ASCII refresh token.
                        int separator = Array.IndexOf(bytes, (byte)0, 1);
                        if (bytes[0] != FormatVersion || separator < 2 || separator > 129 ||
                            separator == bytes.Length - 1)
                            throw new TwitchCredentialVaultException("credential-invalid");
                        string userId = Encoding.ASCII.GetString(bytes, 1, separator - 1);
                        if (!TwitchApi.Identifier(userId, 128))
                            throw new TwitchCredentialVaultException("credential-invalid");
                        for (int i = separator + 1; i < bytes.Length; i++)
                            if (bytes[i] <= 32 || bytes[i] >= 127)
                                throw new TwitchCredentialVaultException("credential-invalid");
                        string refresh = Encoding.ASCII.GetString(bytes, separator + 1, bytes.Length - separator - 1);
                        return TwitchSavedAuthorization.FromVault(clientId, userId, refresh);
                    }
                    finally
                    {
                        Array.Clear(bytes, 0, bytes.Length);
                        Marshal.Copy(bytes, 0, credential.Blob, bytes.Length);
                    }
                }
                finally { CredFree(credentialPointer); }
            });
        }

        public void Replace(TwitchAccessSession session)
        {
            if (session == null || session.ClientId != clientId)
                throw new ArgumentException("Twitch client does not own this session.", nameof(session));
            if (Volatile.Read(ref session.RefreshConsumed) != 0)
                throw new TwitchCredentialVaultException("credential-already-used");
            OnWindows(() =>
            {
                int size = 2 + session.UserId.Length + session.RefreshToken.Length;
                if (size > MaximumBlobBytes)
                    throw new TwitchCredentialVaultException("credential-too-large");

                byte[] bytes = new byte[size];
                var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try
                {
                    bytes[0] = FormatVersion;
                    Encoding.ASCII.GetBytes(session.UserId, 0, session.UserId.Length, bytes, 1);
                    Encoding.ASCII.GetBytes(session.RefreshToken, 0, session.RefreshToken.Length, bytes, 2 + session.UserId.Length);
                    var credential = new Credential
                    {
                        Type = GenericCredential,
                        TargetName = target,
                        BlobSize = size,
                        Blob = pinned.AddrOfPinnedObject(),
                        Persist = PersistOnThisComputer
                    };
                    // CredWrite creates or replaces a single generic credential in
                    // the signed-in user's vault. Only the refresh grant is stored.
                    if (!CredWriteW(ref credential, 0))
                        throw new TwitchCredentialVaultException("credential-write-failed");
                    return true;
                }
                finally
                {
                    Array.Clear(bytes, 0, bytes.Length);
                    pinned.Free();
                }
            });
        }

        public void Delete()
        {
            OnWindows(() =>
            {
                if (!CredDeleteW(target, GenericCredential, 0) && Marshal.GetLastWin32Error() != NotFound)
                    throw new TwitchCredentialVaultException("credential-delete-failed");
                return true;
            });
        }

        private static T OnWindows<T>(Func<T> operation)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("Windows Credential Manager unavailable.");
            try { return operation(); }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException ||
                ex is BadImageFormatException)
            {
                throw new TwitchCredentialVaultException("credential-vault-unavailable");
            }
        }

        // wincred.h CREDENTIALW. FILETIME is two DWORDs, aligned to four bytes.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int BlobSize;
            public IntPtr Blob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr Alias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CredWriteW(ref Credential credential, uint flags);

        [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CredDeleteW(string target, uint type, uint flags);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void CredFree(IntPtr credential);
    }
}
