using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Domain.Entities;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed class AuditLogRepository : IAuditLogRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public AuditLogRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task AppendAsync(
        string actionType,
        string? targetRef,
        string summary,
        CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        await session.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO audit_logs (action_type, target_ref, summary, created_at)
                VALUES (@ActionType, @TargetRef, @Summary, @CreatedAt);
                """,
                new
                {
                    ActionType = actionType,
                    TargetRef = targetRef,
                    Summary = summary,
                    CreatedAt = SqliteEnumMapper.NowIso()
                },
                transaction: session.Transaction,
                cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AuditLog>> GetRecentAsync(int limit = 100, CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        IEnumerable<AuditLog> rows = await conn.QueryAsync<AuditLog>(
            new CommandDefinition(
                """
                SELECT id AS Id, action_type AS ActionType, target_ref AS TargetRef,
                       summary AS Summary, created_at AS CreatedAt
                FROM audit_logs
                ORDER BY id DESC
                LIMIT @Limit;
                """,
                new { Limit = limit },
                cancellationToken: ct));

        return rows.ToList();
    }
}

public sealed class SettingsRepository : ISettingsRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public SettingsRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT setting_value FROM app_settings WHERE setting_key = @Key;",
                new { Key = key },
                cancellationToken: ct));
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        await using SqliteDbSession session = await _connectionFactory.AcquireSessionAsync(ct);
        await session.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO app_settings (setting_key, setting_value, updated_at)
                VALUES (@Key, @Value, @UpdatedAt)
                ON CONFLICT(setting_key) DO UPDATE SET
                    setting_value = excluded.setting_value,
                    updated_at = excluded.updated_at;
                """,
                new { Key = key, Value = value, UpdatedAt = SqliteEnumMapper.NowIso() },
                transaction: session.Transaction,
                cancellationToken: ct));
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default)
    {
        await using SqliteConnection conn = await _connectionFactory.OpenConnectionAsync(ct);
        IEnumerable<SettingRow> rows = await conn.QueryAsync<SettingRow>(
            new CommandDefinition(
                "SELECT setting_key AS SettingKey, setting_value AS SettingValue FROM app_settings;",
                cancellationToken: ct));

        return rows.ToDictionary(r => r.SettingKey, r => r.SettingValue, StringComparer.Ordinal);
    }

    private sealed class SettingRow
    {
        public string SettingKey { get; set; } = string.Empty;
        public string SettingValue { get; set; } = string.Empty;
    }
}
