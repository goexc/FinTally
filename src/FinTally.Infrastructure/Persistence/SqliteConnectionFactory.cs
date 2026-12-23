using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence;

public readonly struct SqliteDbSession : IAsyncDisposable
{
    public SqliteConnection Connection { get; }
    public SqliteTransaction? Transaction { get; }
    private readonly bool _ownsConnection;

    public SqliteDbSession(SqliteConnection connection, SqliteTransaction? transaction, bool ownsConnection)
    {
        Connection = connection;
        Transaction = transaction;
        _ownsConnection = ownsConnection;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsConnection)
        {
            await Connection.DisposeAsync();
        }
    }
}

public interface ISqliteConnectionFactory
{
    string DatabasePath { get; }
    Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default);
    Task<SqliteDbSession> AcquireSessionAsync(CancellationToken ct = default);
}

public sealed class SqliteConnectionFactory : ISqliteConnectionFactory, IUnitOfWork, IDisposable
{
    private sealed class AmbientTransactionContext(SqliteConnection connection, SqliteTransaction transaction)
    {
        public SqliteConnection Connection { get; } = connection;
        public SqliteTransaction Transaction { get; } = transaction;
    }

    private readonly AsyncLocal<AmbientTransactionContext?> _ambient = new();
    private readonly string _connectionString;
    private bool _disposed;

    public string DatabasePath { get; }

    public SqliteConnectionFactory(DatabaseOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            throw new ArgumentException("DatabasePath 不能为空。", nameof(options));
        }

        DatabasePath = Path.GetFullPath(options.DatabasePath);
        string? dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        };

        _connectionString = builder.ToString();
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct);

            // 连接级轻量 PRAGMA（WAL 模式已在 SqliteDatabaseInitializer 中一次性写入库头，避免每次签出触发写探测锁）
            await using SqliteCommand pragmaCmd = conn.CreateCommand();
            pragmaCmd.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA busy_timeout = 5000;
                PRAGMA synchronous = FULL;
                PRAGMA journal_size_limit = 67108864;
                PRAGMA cache_size = -65536;
                PRAGMA temp_store = MEMORY;
                PRAGMA mmap_size = 268435456;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(ct);

            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    public async Task<SqliteDbSession> AcquireSessionAsync(CancellationToken ct = default)
    {
        AmbientTransactionContext? ambient = _ambient.Value;
        if (ambient is not null)
        {
            return new SqliteDbSession(ambient.Connection, ambient.Transaction, ownsConnection: false);
        }

        SqliteConnection conn = await OpenConnectionAsync(ct);
        return new SqliteDbSession(conn, null, ownsConnection: true);
    }

    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken ct = default)
    {
        await ExecuteInTransactionAsync(async token =>
        {
            await action(token);
            return true;
        }, ct);
    }

    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        // 支持嵌套调用：若已处于外层活跃事务，直接复用外层事务
        if (_ambient.Value is not null)
        {
            return await action(ct);
        }

        await using SqliteConnection conn = await OpenConnectionAsync(ct);
        await using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE 提前取得写锁，避免并发升级绕过 busy_timeout
        _ambient.Value = new AmbientTransactionContext(conn, tx);

        try
        {
            T result = await action(ct);
            await tx.CommitAsync(ct);
            return result;
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // 忽略已回滚状态
            }

            throw;
        }
        finally
        {
            _ambient.Value = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (File.Exists(DatabasePath))
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;";
                cmd.ExecuteNonQuery();
            }
        }
        catch
        {
            // 退出阶段忽略瞬态锁或已删除临时库异常
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
