using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopWidgets.Limits.Platform;

// Only opens disposable copies. The WAL index can be rebuilt beside the copy, never in the profile.
internal sealed unsafe class CacheSqlite : IDisposable
{
    static nint Load()
    {
        if (OperatingSystem.IsWindows())
        {
            if (NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "winsqlite3.dll"), out var windows))
                return windows;
            return NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "sqlite3.dll"));
        }
        return NativeLibrary.Load(OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0");
    }

    internal static readonly nint Library = Load();
    static nint Export(string name) => NativeLibrary.GetExport(Library, "sqlite3_" + name);
    static readonly delegate* unmanaged[Cdecl]<byte*, nint*, int, nint, int> Open =
        (delegate* unmanaged[Cdecl]<byte*, nint*, int, nint, int>)Export("open_v2");
    static readonly delegate* unmanaged[Cdecl]<nint, int> Close = (delegate* unmanaged[Cdecl]<nint, int>)Export("close_v2");
    static readonly delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, nint, int> Prepare =
        (delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, nint, int>)Export("prepare_v2");
    static readonly delegate* unmanaged[Cdecl]<nint, int> Step = (delegate* unmanaged[Cdecl]<nint, int>)Export("step");
    static readonly delegate* unmanaged[Cdecl]<nint, int> FinalizeStatement = (delegate* unmanaged[Cdecl]<nint, int>)Export("finalize");
    static readonly delegate* unmanaged[Cdecl]<nint, int, long> Int64 = (delegate* unmanaged[Cdecl]<nint, int, long>)Export("column_int64");
    static readonly delegate* unmanaged[Cdecl]<nint, int, int> Bytes = (delegate* unmanaged[Cdecl]<nint, int, int>)Export("column_bytes");
    static readonly delegate* unmanaged[Cdecl]<nint, int, void*> Blob = (delegate* unmanaged[Cdecl]<nint, int, void*>)Export("column_blob");

    readonly nint db;

    public CacheSqlite(string path)
    {
        const int ReadOnly = 1;
        nint handle = 0;
        fixed (byte* name = Encoding.UTF8.GetBytes(path + "\0"))
        {
            if (Open(name, &handle, ReadOnly, 0) != 0)
            {
                if (handle != 0) Close(handle);
                throw new InvalidDataException();
            }
        }
        db = handle;
    }

    public void Dispose() => Close(db);

    public Statement Query(string sql)
    {
        nint statement = 0;
        fixed (byte* query = Encoding.UTF8.GetBytes(sql + "\0"))
            if (Prepare(db, query, -1, &statement, 0) != 0 || statement == 0) throw new InvalidDataException();
        return new Statement(statement);
    }

    internal sealed class Statement(nint statement) : IDisposable
    {
        public bool Next() => Step(statement) switch
        {
            100 => true,  // SQLITE_ROW
            101 => false, // SQLITE_DONE
            _ => throw new InvalidDataException()
        };
        public long Number(int column) => Int64(statement, column);
        // SQLite owns this span until the next step or finalize.
        public ReadOnlySpan<byte> Data(int column, int max)
        {
            void* data = Blob(statement, column);
            int length = Bytes(statement, column);
            return data != null && length > 0 && length <= max ? new ReadOnlySpan<byte>(data, length) : default;
        }
        public void Dispose() => FinalizeStatement(statement);
    }
}
