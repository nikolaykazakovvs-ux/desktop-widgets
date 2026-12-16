using System;
using System.IO;
using System.Runtime.InteropServices;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

internal static class ClaudeSqlFixture
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int Exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint arg, nint error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int Close(nint db);
    static T Api<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(CacheSqlite.Library, "sqlite3_" + name));

    public static string Write(string profile, int shard, string inserts, bool wal = false)
    {
        string cache = Directory.CreateDirectory(Path.Combine(profile, "Cache", "Cache_Data")).FullName;
        File.WriteAllText(Path.Combine(cache, "index"), "SQLCacheWal3");
        string file = Path.Combine(cache, "sqldb" + shard);
        string source = Path.Combine(profile, Guid.NewGuid().ToString("N"));
        Assert.Equal(0, Api<Open>("open")(source, out var db));
        try
        {
            // Checkpoint the schema only. The inserted response is invisible without the WAL.
            string sql = """
                CREATE TABLE resources(res_id INTEGER PRIMARY KEY, last_used INTEGER, doomed INTEGER, cache_key TEXT);
                CREATE TABLE blobs(blob_id INTEGER PRIMARY KEY, res_id INTEGER, start INTEGER, end INTEGER, check_sum INTEGER, blob BLOB);
                """ + (wal ? "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;" : "") + inserts;
            Assert.Equal(0, Api<Exec>("exec")(db, sql, 0, 0, 0));
            File.Copy(source, file, true);
            if (wal) File.Copy(source + "-wal", file + "-wal", true);
        }
        finally { Api<Close>("close")(db); }
        return file;
    }

    public static string Row(int id, DateTime time, string key, byte[] body, int gap = 0, int doomed = 0)
    {
        int split = body.Length / 2;
        return FormattableString.Invariant($"""
            INSERT INTO resources VALUES({id},{time.ToFileTimeUtc() / 10},{doomed},'{key.Replace("'", "''")}');
            INSERT INTO blobs VALUES(NULL,{id},{split + gap},{body.Length + gap},0,X'{Convert.ToHexString(body.AsSpan(split))}');
            INSERT INTO blobs VALUES(NULL,{id},0,{split},0,X'{Convert.ToHexString(body.AsSpan(0, split))}');
            """);
    }
}
