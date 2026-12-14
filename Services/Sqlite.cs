using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace iMag.Services;

/// <summary>一行查询结果。只在 <see cref="SqliteDb.Query"/> 的回调内部有效，别往外面带。</summary>
internal readonly struct SqliteRow
{
    private readonly IntPtr _stmt;
    internal SqliteRow(IntPtr stmt) => _stmt = stmt;

    /// <summary>SQLite 类型：1=整数 2=浮点 3=文本 4=blob 5=NULL。</summary>
    public int Type(int index) => SqliteNative.sqlite3_column_type(_stmt, index);
    public bool IsNull(int index) => Type(index) == 5;
    public long Int(int index) => SqliteNative.sqlite3_column_int64(_stmt, index);

    public string? Text(int index)
    {
        if (IsNull(index)) return null;
        var p = SqliteNative.sqlite3_column_text(_stmt, index);
        return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
    }
}

/// <summary>
/// 极简 SQLite 只读封装，直接吃 Windows 自带的 winsqlite3.dll。
///
/// 为什么不引第三方包：本项目只用来读**本机备份里**的通讯录 / 书签数据库，
/// 一次只跑几条 SELECT；为这点需求多带一个 SQLite 原生库（还要处理 x64/arm64 两套）
/// 不划算。winsqlite3 从 Windows 10 起就是系统组件，免依赖。
/// </summary>
internal sealed class SqliteDb : IDisposable
{
    private IntPtr _db;
    private bool _disposed;

    private SqliteDb(IntPtr db) => _db = db;

    /// <summary>只读打开；失败返回 null（调用方按「读不到」处理）。</summary>
    public static SqliteDb? Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return null;
        try
        {
            // 1 = SQLITE_OPEN_READONLY：绝不改动用户备份里的任何字节
            int rc = SqliteNative.sqlite3_open_v2(path, out IntPtr db, 1, IntPtr.Zero);
            if (rc != 0)
            {
                if (db != IntPtr.Zero) SqliteNative.sqlite3_close(db);
                App.Log($"SQLite 打开失败（{rc}）: {System.IO.Path.GetFileName(path)}");
                return null;
            }
            return new SqliteDb(db);
        }
        catch (DllNotFoundException)
        {
            App.Log("系统里没有 winsqlite3.dll，无法读取备份数据库");
            return null;
        }
        catch (Exception ex)
        {
            App.Log("SQLite 打开异常: " + ex.Message);
            return null;
        }
    }

    /// <summary>执行一条查询，逐行回调；返回行数。</summary>
    public int Query(string sql, Action<SqliteRow> onRow, params string?[] args)
    {
        if (_db == IntPtr.Zero) return 0;

        IntPtr stmt = IntPtr.Zero;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(sql + "\0");
            if (SqliteNative.sqlite3_prepare_v2(_db, bytes, -1, out stmt, IntPtr.Zero) != 0)
            {
                var errPtr = SqliteNative.sqlite3_errmsg(_db);
                var message = errPtr == IntPtr.Zero ? "?" : Marshal.PtrToStringUTF8(errPtr);
                App.Log($"SQLite 语句准备失败: {message}，SQL={Shorten(sql)}");
                return 0;
            }

            for (int i = 0; i < args.Length; i++) Bind(stmt, i + 1, args[i]);

            int rows = 0;
            while (SqliteNative.sqlite3_step(stmt) == 100)   // 100 = SQLITE_ROW
            {
                onRow(new SqliteRow(stmt));
                rows++;
            }
            return rows;
        }
        catch (Exception ex)
        {
            App.Log("SQLite 查询异常: " + ex.Message);
            return 0;
        }
        finally
        {
            if (stmt != IntPtr.Zero) SqliteNative.sqlite3_finalize(stmt);
        }
    }

    /// <summary>表是否存在（通讯录 / 书签库在不同 iOS 版本上表名可能不一样）。</summary>
    public bool HasTable(string table)
    {
        int n = 0;
        Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name = ? LIMIT 1",
              _ => n++, table);
        return n > 0;
    }

    /// <summary>取表的列名集合（用来做跨版本兼容：缺列就不查那一列）。</summary>
    public HashSet<string> Columns(string table)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // PRAGMA 不支持参数绑定，表名来自本文件的常量，不存在注入面
        Query($"PRAGMA table_info(\"{table}\")", row =>
        {
            var name = row.Text(1);
            if (!string.IsNullOrEmpty(name)) set.Add(name);
        });
        return set;
    }

    private static void Bind(IntPtr stmt, int index, string? value)
    {
        if (value == null)
        {
            SqliteNative.sqlite3_bind_null(stmt, index);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        // 最后一个参数 = SQLITE_TRANSIENT(-1)：让 SQLite 立刻复制，托管数组随后就可回收
        SqliteNative.sqlite3_bind_text(stmt, index, bytes, bytes.Length, new IntPtr(-1));
    }

    private static string Shorten(string sql)
        => sql.Length <= 120 ? sql : sql[..120] + "…";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_db != IntPtr.Zero)
        {
            try { SqliteNative.sqlite3_close(_db); } catch { }
            _db = IntPtr.Zero;
        }
    }
}

/// <summary>winsqlite3 的 P/Invoke 声明（只列用得到的几个）。</summary>
internal static class SqliteNative
{
    private const string Dll = "winsqlite3.dll";

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr db, int flags, IntPtr vfs);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_close(IntPtr db);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int numBytes,
        out IntPtr stmt, IntPtr tail);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_step(IntPtr stmt);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_bind_null(IntPtr stmt, int index);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int numBytes,
        IntPtr destructor);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern IntPtr sqlite3_column_text(IntPtr stmt, int index);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern int sqlite3_column_type(IntPtr stmt, int index);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern long sqlite3_column_int64(IntPtr stmt, int index);

    [DllImport(Dll, ExactSpelling = true)]
    internal static extern IntPtr sqlite3_errmsg(IntPtr db);
}
