using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DisposablePersonnel.Persistence
{
    public sealed class SqliteStoreException : IOException
    {
        public int ResultCode { get; }
        internal SqliteStoreException(int code) : base("SQLite operation failed (" +
            code.ToString(CultureInfo.InvariantCulture) + ").") { ResultCode = code; }
    }

    // A managed snapshot of one row. No SQLite-owned pointers escape the statement.
    public sealed class SqliteRow
    {
        private readonly object[] values;
        internal SqliteRow(object[] values) { this.values = values; }
        public bool IsNull(int column) => values[column] == null;
        public string GetString(int column) => (string)values[column];
        public long GetInt64(int column) => (long)values[column];
        public double GetDouble(int column) => Convert.ToDouble(values[column], CultureInfo.InvariantCulture);
        public byte[] GetBlob(int column) => (byte[])values[column];
    }

    // A single serialized connection. SQL is developer-owned, and all data is
    // passed as parameters. No statement, reader, or transaction escapes its call.
    public sealed class SqliteStore : IDisposable
    {
        private const int Row = 100, Done = 101;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly IntPtr Transient = new IntPtr(-1);
        private readonly object gate = new object();
        private readonly SystemSqlite api;
        private IntPtr db;
        private int transactionDepth, activeStatements;
        private bool faulted;
        private readonly bool readOnly;

        public SqliteStore(string path) : this(path, false) { }

        public SqliteStore(string path, bool readOnly)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
                throw new ArgumentException("Database path required.", nameof(path));
            string filename = path == ":memory:" ? path : Path.GetFullPath(path);
            this.readOnly = readOnly;
            if (readOnly && filename == ":memory:") throw new ArgumentException("Read-only database requires an existing file.", nameof(path));
            if (!readOnly && filename != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(filename));
            api = SystemSqlite.Instance.Value;
            try
            {
                const int openReadOnly = 1, openReadWrite = 2, openCreate = 4, openFullMutex = 0x10000;
                Check(api.Open(Utf8.GetBytes(filename + "\0"), out db, (readOnly ? openReadOnly : openReadWrite | openCreate) | openFullMutex, IntPtr.Zero));
                Check(api.BusyTimeout(db, 5000));
                Execute("PRAGMA foreign_keys=ON");
                if (!Equals(Scalar("PRAGMA foreign_keys"), 1L))
                    throw new PlatformNotSupportedException("System SQLite lacks foreign-key enforcement.");
            }
            catch { Close(); throw; }
        }

        // The shared marker's version belongs to this envelope. Domain stores
        // manage their own schema migrations separately. A misplaced/foreign
        // file is rejected before any domain schema or data is changed.
        public string RequireKind(string kind, string channelId, string profileId)
        {
            if (string.IsNullOrWhiteSpace(kind) || !PersonnelJournal.ValidScopeId(channelId) ||
                !PersonnelJournal.ValidScopeId(profileId))
                throw new ArgumentException("Database kind, channel and profile are required.");
            return Transaction(() =>
            {
                long markerCount = (long)Scalar("SELECT count(*) FROM main.sqlite_master WHERE type='table' AND name='dp_database'");
                if (markerCount == 0)
                {
                    if (readOnly) throw new InvalidDataException("Missing database identity.");
                    if ((long)Scalar("SELECT count(*) FROM main.sqlite_master") != 0)
                        throw new InvalidDataException("Unrecognized database schema.");
                    Execute("CREATE TABLE dp_database (id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL, " +
                        "kind TEXT NOT NULL, channel TEXT NOT NULL, profile TEXT NOT NULL, instance TEXT NOT NULL)");
                    Execute("INSERT INTO dp_database VALUES(1,1,?,?,?,?)", kind, channelId, profileId, Guid.NewGuid().ToString("N"));
                }
                var ids = Query("SELECT instance FROM dp_database WHERE id=1 AND version=1 AND " +
                    "kind=? COLLATE BINARY AND channel=? COLLATE BINARY AND profile=? COLLATE BINARY " +
                    "AND (SELECT count(*) FROM dp_database)=1",
                    row => row.GetString(0), kind, channelId, profileId);
                if (ids.Count != 1 || !Guid.TryParseExact(ids[0], "N", out var instance) || instance == Guid.Empty)
                    throw new InvalidDataException("Database kind, version or scope mismatch.");
                return ids[0];
            });
        }

        public int Execute(string sql, params object[] values)
        {
            return WithStatement(sql, values, statement =>
            {
                int before = api.TotalChanges(db);
                int result;
                do { result = api.Step(statement); } while (result == Row);
                ExpectDone(result);
                return api.TotalChanges(db) == before ? 0 : api.Changes(db);
            });
        }

        public object Scalar(string sql, params object[] values)
        {
            return WithStatement(sql, values, statement =>
            {
                object value = null;
                int result = api.Step(statement);
                if (result == Row)
                {
                    value = ReadValue(statement, 0);
                    do { result = api.Step(statement); } while (result == Row);
                }
                ExpectDone(result);
                return value;
            });
        }

        public List<T> Query<T>(string sql, Func<SqliteRow, T> read, params object[] values)
        {
            if (read == null) throw new ArgumentNullException(nameof(read));
            return WithStatement(sql, values, statement =>
            {
                int columns = api.ColumnCount(statement);
                var rows = new List<T>();
                int result;
                while ((result = api.Step(statement)) == Row)
                {
                    var fields = new object[columns];
                    for (int i = 0; i < columns; i++) fields[i] = ReadValue(statement, i);
                    rows.Add(read(new SqliteRow(fields)));
                }
                ExpectDone(result);
                return rows;
            });
        }

        public void Transaction(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            Transaction(() => { action(); return true; });
        }

        public T Transaction<T>(Func<T> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            lock (gate)
            {
                bool outer = transactionDepth == 0;
                string savepoint = "dp_save_" + transactionDepth.ToString(CultureInfo.InvariantCulture);
                Execute(outer ? (readOnly ? "BEGIN" : "BEGIN IMMEDIATE") : "SAVEPOINT " + savepoint);
                transactionDepth++;
                try
                {
                    T result = action();
                    Execute(outer ? "COMMIT" : "RELEASE " + savepoint);
                    return result;
                }
                catch
                {
                    try
                    {
                        // A serious SQLite I/O failure may already have rolled
                        // back the transaction; preserve the original exception.
                        if (api.AutoCommit(db) == 0)
                        {
                            Execute(outer ? "ROLLBACK" : "ROLLBACK TO " + savepoint);
                            if (!outer) Execute("RELEASE " + savepoint);
                        }
                    }
                    catch { faulted = true; }
                    throw;
                }
                finally { transactionDepth--; }
            }
        }

        private T WithStatement<T>(string sql, object[] values, Func<IntPtr, T> run)
        {
            if (string.IsNullOrWhiteSpace(sql) || sql.IndexOf('\0') >= 0)
                throw new ArgumentException("One SQL statement required.", nameof(sql));
            // C# treats a sole uncast null at the call site as a null params
            // array. It denotes one SQL NULL, matching an explicitly boxed null.
            if (values == null) values = new object[] { null };
            lock (gate)
            {
                if (db == IntPtr.Zero) throw new ObjectDisposedException(nameof(SqliteStore));
                if (faulted) throw new InvalidOperationException("Database connection requires reopening.");
                if (transactionDepth != 0 && api.AutoCommit(db) != 0)
                    throw new InvalidOperationException("Database transaction has already rolled back.");
                IntPtr statement = IntPtr.Zero;
                activeStatements++;
                try
                {
                    byte[] bytes = Utf8.GetBytes(sql + "\0");
                    var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                    try
                    {
                        var start = pinned.AddrOfPinnedObject();
                        Check(api.Prepare(db, start, bytes.Length, out statement, out var tail));
                        int end = checked((int)(tail.ToInt64() - start.ToInt64()));
                        if (statement == IntPtr.Zero || end < 0 || end > bytes.Length ||
                            (end < bytes.Length - 1 && !string.IsNullOrWhiteSpace(Utf8.GetString(bytes, end, bytes.Length - 1 - end))))
                            throw new ArgumentException("One SQL statement required.", nameof(sql));
                    }
                    finally { pinned.Free(); }

                    if (api.ParameterCount(statement) != values.Length)
                        throw new ArgumentException("SQL parameter count mismatch.", nameof(values));
                    for (int i = 0; i < values.Length; i++) Bind(statement, i + 1, values[i]);
                    return run(statement);
                }
                finally
                {
                    if (statement != IntPtr.Zero) api.FinalizeStatement(statement);
                    activeStatements--;
                }
            }
        }

        private void Bind(IntPtr statement, int position, object value)
        {
            int result;
            if (value == null || value is DBNull) result = api.BindNull(statement, position);
            else if (value is string text)
            {
                byte[] bytes = Utf8.GetBytes(text + "\0");
                result = api.BindText(statement, position, bytes, bytes.Length - 1, Transient);
            }
            else if (value is byte[] blob)
            {
                result = blob.Length == 0 ? api.BindZeroBlob(statement, position, 0) :
                    api.BindBlob(statement, position, blob, blob.Length, Transient);
            }
            else if (value is bool flag) result = api.BindInt64(statement, position, flag ? 1L : 0L);
            else if (value is double || value is float) result = api.BindDouble(statement, position, Convert.ToDouble(value));
            else if (value is long || value is int || value is short || value is byte ||
                     value is uint || value is ushort || value is sbyte)
                result = api.BindInt64(statement, position, Convert.ToInt64(value));
            else throw new ArgumentException("Unsupported SQLite parameter type.", nameof(value));
            Check(result);
        }

        private object ReadValue(IntPtr statement, int column)
        {
            int type = api.ColumnType(statement, column);
            switch (type)
            {
                case 1: return api.ColumnInt64(statement, column);
                case 2: return api.ColumnDouble(statement, column);
                case 3:
                case 4:
                    IntPtr data = type == 3 ? api.ColumnText(statement, column) : api.ColumnBlob(statement, column);
                    int length = api.ColumnBytes(statement, column);
                    if (data == IntPtr.Zero && (length != 0 || api.ErrorCode(db) == 7))
                        throw new SqliteStoreException(7);
                    byte[] bytes = new byte[length];
                    if (length != 0) Marshal.Copy(data, bytes, 0, length);
                    if (type == 3) return Utf8.GetString(bytes);
                    return bytes;
                case 5: return null;
                default: throw new InvalidDataException("Unrecognized SQLite storage class.");
            }
        }

        private static void Check(int code) { if (code != 0) throw new SqliteStoreException(code); }
        private static void ExpectDone(int code) { if (code != Done) throw new SqliteStoreException(code); }

        private void Close()
        {
            if (db != IntPtr.Zero) { api.Close(db); db = IntPtr.Zero; }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (activeStatements != 0 || transactionDepth != 0)
                    throw new InvalidOperationException("Cannot close an active database operation.");
                Close();
                GC.SuppressFinalize(this);
            }
        }

        ~SqliteStore() { Close(); }
    }

    // Resolve the OS-provided SQLite once. The Windows system build uses
    // stdcall on x86; the platform default maps to cdecl on Unix.
    internal sealed class SystemSqlite
    {
        internal static readonly Lazy<SystemSqlite> Instance = new Lazy<SystemSqlite>(() => new SystemSqlite());
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int OpenFn(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int PrepareFn(IntPtr db, IntPtr sql, int length, out IntPtr statement, out IntPtr tail);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int HandleFn(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int IndexedFn(IntPtr handle, int value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int BindLongFn(IntPtr statement, int index, long value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int BindDoubleFn(IntPtr statement, int index, double value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int BindBytesFn(IntPtr statement, int index, byte[] bytes, int length, IntPtr destructor);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int BindZeroFn(IntPtr statement, int index, int length);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long LongColumnFn(IntPtr statement, int column);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate double DoubleColumnFn(IntPtr statement, int column);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate IntPtr PointerColumnFn(IntPtr statement, int column);

        internal readonly OpenFn Open;
        internal readonly PrepareFn Prepare;
        internal readonly HandleFn Close, FinalizeStatement, Step, ParameterCount, ColumnCount,
            AutoCommit, ErrorCode, Changes, TotalChanges;
        internal readonly IndexedFn BusyTimeout, BindNull, ColumnType, ColumnBytes;
        internal readonly BindLongFn BindInt64;
        internal readonly BindDoubleFn BindDouble;
        internal readonly BindBytesFn BindText, BindBlob;
        internal readonly BindZeroFn BindZeroBlob;
        internal readonly LongColumnFn ColumnInt64;
        internal readonly DoubleColumnFn ColumnDouble;
        internal readonly PointerColumnFn ColumnText, ColumnBlob;

        private SystemSqlite()
        {
            // Hold one library reference for the process lifetime while the
            // managed delegates are callable; release it if binding fails.
            IntPtr library;
            Func<IntPtr, string, IntPtr> symbol;
            Action<IntPtr> release;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                library = LoadLibraryExW("winsqlite3.dll", IntPtr.Zero, 0x800); // LOAD_LIBRARY_SEARCH_SYSTEM32
                symbol = GetProcAddress;
                release = handle => FreeLibrary(handle);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                library = Mac.Open("/usr/lib/libsqlite3.dylib", 2);
                symbol = Mac.Symbol;
                release = handle => Mac.Close(handle);
            }
            else
            {
                try
                {
                    library = Linux.Open("libsqlite3.so.0", 2);
                    symbol = Linux.Symbol;
                    release = handle => Linux.Close(handle);
                }
                catch (DllNotFoundException)
                {
                    // musl exposes dlopen from libc instead of a separate libdl.
                    library = LibC.Open("libsqlite3.so.0", 2);
                    symbol = LibC.Symbol;
                    release = handle => LibC.Close(handle);
                }
            }

            if (library == IntPtr.Zero) throw new PlatformNotSupportedException("System SQLite is unavailable.");
            T Resolve<T>(string name) where T : Delegate
            {
                IntPtr pointer = symbol(library, "sqlite3_" + name);
                if (pointer == IntPtr.Zero) throw new PlatformNotSupportedException("System SQLite lacks a required API.");
                return Marshal.GetDelegateForFunctionPointer<T>(pointer);
            }

            try
            {
                Open = Resolve<OpenFn>("open_v2");
                Close = Resolve<HandleFn>("close_v2");
                Prepare = Resolve<PrepareFn>("prepare_v2");
                FinalizeStatement = Resolve<HandleFn>("finalize");
                Step = Resolve<HandleFn>("step");
                Changes = Resolve<HandleFn>("changes");
                TotalChanges = Resolve<HandleFn>("total_changes");
                AutoCommit = Resolve<HandleFn>("get_autocommit");
                ErrorCode = Resolve<HandleFn>("errcode");
                BusyTimeout = Resolve<IndexedFn>("busy_timeout");
                ParameterCount = Resolve<HandleFn>("bind_parameter_count");
                BindNull = Resolve<IndexedFn>("bind_null");
                BindInt64 = Resolve<BindLongFn>("bind_int64");
                BindDouble = Resolve<BindDoubleFn>("bind_double");
                BindText = Resolve<BindBytesFn>("bind_text");
                BindBlob = Resolve<BindBytesFn>("bind_blob");
                BindZeroBlob = Resolve<BindZeroFn>("bind_zeroblob");
                ColumnCount = Resolve<HandleFn>("column_count");
                ColumnType = Resolve<IndexedFn>("column_type");
                ColumnBytes = Resolve<IndexedFn>("column_bytes");
                ColumnInt64 = Resolve<LongColumnFn>("column_int64");
                ColumnDouble = Resolve<DoubleColumnFn>("column_double");
                ColumnText = Resolve<PointerColumnFn>("column_text");
                ColumnBlob = Resolve<PointerColumnFn>("column_blob");
            }
            catch { release(library); throw; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetProcAddress(IntPtr library, string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool FreeLibrary(IntPtr library);

        private static class Linux
        {
            [DllImport("libdl.so.2", EntryPoint = "dlopen")] internal static extern IntPtr Open(string name, int flags);
            [DllImport("libdl.so.2", EntryPoint = "dlsym")] internal static extern IntPtr Symbol(IntPtr library, string name);
            [DllImport("libdl.so.2", EntryPoint = "dlclose")] internal static extern int Close(IntPtr library);
        }
        private static class LibC
        {
            [DllImport("libc", EntryPoint = "dlopen")] internal static extern IntPtr Open(string name, int flags);
            [DllImport("libc", EntryPoint = "dlsym")] internal static extern IntPtr Symbol(IntPtr library, string name);
            [DllImport("libc", EntryPoint = "dlclose")] internal static extern int Close(IntPtr library);
        }
        private static class Mac
        {
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlopen")] internal static extern IntPtr Open(string name, int flags);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlsym")] internal static extern IntPtr Symbol(IntPtr library, string name);
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlclose")] internal static extern int Close(IntPtr library);
        }
    }
}
