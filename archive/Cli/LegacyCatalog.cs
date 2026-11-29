using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace LTEXP.Cli;

internal static class LegacyCatalog
{
    private sealed record Cartridge(Guid Uuid,string? Barcode,string Serial,string? Generation,long IndexMaxMiB,long IndexRemainingMiB,long DataMaxMiB,long DataRemainingMiB,DateTimeOffset SeenUtc);
    internal static void Run(Arguments args)
    {
        string source = SafePaths.Full(args.Required("--database"));
        string history = SafePaths.Full(args.Required("--history"));
        SafePaths.NoLinks(source);
        if (!File.Exists(source)) throw new FileNotFoundException("Select an existing LTOG tapes.db",source);
        SafePaths.Separate(source,history);
        using var guard = Media.Lock(history,".ltexp-history-lock");
        nint db = 0, statement = 0;
        var records = new List<Cartridge>();
        try {
            Check(sqlite3_open_v2(source,out db,1,0)); // SQLITE_OPEN_READONLY
            const string sql = "SELECT uuid,barcode,serial,generation,index_max_mib,index_rem_mib,data_max_mib,data_rem_mib,seen_utc FROM tape ORDER BY uuid";
            Check(sqlite3_prepare_v2(db,sql,-1,out statement,0));
            int status;
            while ((status = sqlite3_step(statement)) == 100) {
                string? Text(int index) => Marshal.PtrToStringUTF8(sqlite3_column_text(statement,index));
                records.Add(new(Guid.Parse(Text(0)!),Text(1),Text(2) ?? "",Text(3),sqlite3_column_int64(statement,4),sqlite3_column_int64(statement,5),sqlite3_column_int64(statement,6),sqlite3_column_int64(statement,7),DateTimeOffset.Parse(Text(8)!,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind)));
            }
            if (status != 101) Check(status);
        } finally { if (statement != 0) sqlite3_finalize(statement); if (db != 0) sqlite3_close(db); }
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(new {version=1, origin="LTOG tapes.db",cartridges=records});
        string name="ltog-"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()+".json";
        string path=SafePaths.Child(history,name);
        Media.Atomic(path,bytes);
        Console.WriteLine($"Imported {records.Count} historical cartridge observations into {path}");
        void Check(int result) { if(result!=0) throw new IOException(db==0 ? $"Cannot read LTOG database ({result})." : Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "SQLite error"); }
    }
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path,out nint db,int flags,nint vfs);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(nint db,[MarshalAs(UnmanagedType.LPUTF8Str)] string sql,int length,out nint stmt,nint tail);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_step(nint stmt);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern nint sqlite3_column_text(nint stmt,int index);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(nint stmt,int index);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern nint sqlite3_errmsg(nint db);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint stmt);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_close(nint db);
}
