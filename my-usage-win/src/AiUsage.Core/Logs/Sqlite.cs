using System.Runtime.InteropServices;
using System.Text;

namespace AiUsage.Logs;

/// <summary>Reads blobs out of a database with the SQLite every system already has, so the apps need not bring one.</summary>
internal sealed class Sqlite : IDisposable
{
    private const string Library = "usagetop-sqlite";
    private const int ReadOnly = 1, ReadWrite = 2, Uri = 0x40, Row = 100;

    static Sqlite() => NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, static (name, assembly, path) =>
    {
        if (name != Library) return IntPtr.Zero;
        var names = OperatingSystem.IsWindows() ? ["winsqlite3"] : OperatingSystem.IsMacOS() ? ["/usr/lib/libsqlite3.dylib"] : new[] { "libsqlite3.so.0", "libsqlite3.so" };
        return names.Select(candidate => NativeLibrary.TryLoad(candidate, out var handle) ? handle : IntPtr.Zero).FirstOrDefault(handle => handle != IntPtr.Zero);
    });

    private IntPtr _database;

    private Sqlite(IntPtr database) => _database = database;

    /// <summary>
    /// Null when the file is no database, is locked, or the system has no SQLite.
    /// A cleanly-closed WAL database has no -shm file, so plain ReadOnly fails on
    /// prepare with SQLITE_CANTOPEN; immutable=1 reads it without creating -shm/-wal.
    /// When a non-empty -wal is present, ReadOnly reads the live WAL, falling back to
    /// ReadWrite + query_only if a crashed process left an orphaned -wal without -shm.
    /// </summary>
    public static Sqlite? Open(string path)
    {
        try
        {
            var wal = path + "-wal";
            var liveWal = File.Exists(wal) && new FileInfo(wal).Length > 0;
            if (!liveWal && OpenRaw(FileUri(path) + "?immutable=1", ReadOnly | Uri) is { } immutable) return immutable;
            if (OpenRaw(path, ReadOnly) is { } ro)
            {
                if (ro.CanRead()) return ro;
                ro.Dispose();
            }
            if (OpenRaw(path, ReadWrite) is { } rw)
            {
                sqlite3_exec(rw._database, Encoding.UTF8.GetBytes("PRAGMA query_only = ON;\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (rw.CanRead()) return rw;
                rw.Dispose();
            }
            return null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static Sqlite? OpenRaw(string target, int flags)
    {
        var opened = sqlite3_open_v2(Encoding.UTF8.GetBytes(target + "\0"), out var database, flags, IntPtr.Zero) == 0;
        if (opened)
        {
            sqlite3_busy_timeout(database, 500);
            return new Sqlite(database);
        }
        if (database != IntPtr.Zero) sqlite3_close_v2(database);
        return null;
    }

    private static string FileUri(string path)
    {
        var normalized = Path.GetFullPath(path).Replace('\\', '/');
        var escaped = normalized.Replace("%", "%25").Replace("?", "%3F").Replace("#", "%23");
        return escaped.StartsWith('/') ? "file://" + escaped : "file:///" + escaped;
    }

    private bool CanRead()
    {
        if (sqlite3_prepare_v2(_database, Encoding.UTF8.GetBytes("SELECT 1 FROM sqlite_master LIMIT 1\0"), -1, out var statement, IntPtr.Zero) != 0) return false;
        sqlite3_finalize(statement);
        return true;
    }

    /// <summary>The first column of every row. A query that fails has none.</summary>
    public IEnumerable<byte[]> Blobs(string query)
    {
        if (sqlite3_prepare_v2(_database, Encoding.UTF8.GetBytes(query + "\0"), -1, out var statement, IntPtr.Zero) != 0) yield break;
        try
        {
            while (sqlite3_step(statement) == Row)
            {
                var size = sqlite3_column_bytes(statement, 0);
                var blob = new byte[size];
                if (size > 0 && sqlite3_column_blob(statement, 0) is var data && data != IntPtr.Zero) Marshal.Copy(data, blob, 0, size);
                yield return blob;
            }
        }
        finally { sqlite3_finalize(statement); }
    }

    public void Dispose()
    {
        if (_database != IntPtr.Zero) sqlite3_close_v2(_database);
        _database = IntPtr.Zero;
    }

    [DllImport(Library)] private static extern int sqlite3_open_v2(byte[] path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport(Library)] private static extern int sqlite3_busy_timeout(IntPtr database, int milliseconds);
    [DllImport(Library)] private static extern int sqlite3_exec(IntPtr database, byte[] sql, IntPtr callback, IntPtr arg, IntPtr error);
    [DllImport(Library)] private static extern int sqlite3_prepare_v2(IntPtr database, byte[] query, int length, out IntPtr statement, IntPtr rest);
    [DllImport(Library)] private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library)] private static extern int sqlite3_column_bytes(IntPtr statement, int column);
    [DllImport(Library)] private static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
    [DllImport(Library)] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library)] private static extern int sqlite3_close_v2(IntPtr database);
}
