using Microsoft.Data.SqlClient;

namespace Loen.Integration.SageSF.Sync;

public sealed class SyncConflictRepository
{
    private readonly string _connectionString;

    public SyncConflictRepository(IConfiguration config)
    {
        _connectionString = config.GetConnectionString("EIMDB")
            ?? throw new InvalidOperationException("ConnectionStrings:EIMDB is not configured.");
    }

    public async Task<int> InsertAsync(SyncConflict conflict, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO sync_conflict
                (entity, sage_key, sf_id, field_name, sage_value, sf_value,
                 sage_modified, sf_modified)
            OUTPUT INSERTED.id
            VALUES
                (@Entity, @SageKey, @SfId, @FieldName, @SageValue, @SfValue,
                 @SageModified, @SfModified)
            """;

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@Entity", conflict.Entity);
        cmd.Parameters.AddWithValue("@SageKey", conflict.SageKey);
        cmd.Parameters.AddWithValue("@SfId", (object?)conflict.SfId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@FieldName", conflict.FieldName);
        cmd.Parameters.AddWithValue("@SageValue", (object?)conflict.SageValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@SfValue", (object?)conflict.SfValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@SageModified", (object?)conflict.SageModified ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@SfModified", (object?)conflict.SfModified ?? DBNull.Value);

        await conn.OpenAsync(ct);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<SyncConflict>> GetUnreviewedAsync(
        int limit = 100, CancellationToken ct = default)
    {
        const string sql = """
            SELECT TOP(@Limit) id, entity, sage_key, sf_id, field_name,
                   sage_value, sf_value, sage_modified, sf_modified,
                   resolution, resolved_value, reviewed, created_at
            FROM sync_conflict
            WHERE reviewed = 0
            ORDER BY created_at
            """;

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@Limit", limit);

        await conn.OpenAsync(ct);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadListAsync(reader, ct);
    }

    public async Task ResolveAsync(
        int id, string resolution, string? resolvedValue, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE sync_conflict
            SET resolution = @Resolution, resolved_value = @ResolvedValue, reviewed = 1
            WHERE id = @Id
            """;

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@Id", id);
        cmd.Parameters.AddWithValue("@Resolution", resolution);
        cmd.Parameters.AddWithValue("@ResolvedValue", (object?)resolvedValue ?? DBNull.Value);

        await conn.OpenAsync(ct);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> CountUnreviewedAsync(CancellationToken ct = default)
    {
        const string sql = "SELECT COUNT(1) FROM sync_conflict WHERE reviewed = 0";

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);

        await conn.OpenAsync(ct);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<IReadOnlyList<SyncConflict>> ReadListAsync(
        SqlDataReader reader, CancellationToken ct)
    {
        var results = new List<SyncConflict>();
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SyncConflict
            {
                Id = reader.GetInt32(0),
                Entity = reader.GetString(1),
                SageKey = reader.GetString(2),
                SfId = reader["sf_id"] as string,
                FieldName = reader.GetString(4),
                SageValue = reader["sage_value"] as string,
                SfValue = reader["sf_value"] as string,
                SageModified = reader["sage_modified"] as DateTime?,
                SfModified = reader["sf_modified"] as DateTime?,
                Resolution = reader["resolution"] as string,
                ResolvedValue = reader["resolved_value"] as string,
                Reviewed = reader.GetBoolean(11),
                CreatedAt = reader.GetDateTime(12),
            });
        }
        return results;
    }
}

public sealed class SyncConflict
{
    public int Id { get; init; }
    public required string Entity { get; init; }
    public required string SageKey { get; init; }
    public string? SfId { get; init; }
    public required string FieldName { get; init; }
    public string? SageValue { get; init; }
    public string? SfValue { get; init; }
    public DateTime? SageModified { get; init; }
    public DateTime? SfModified { get; init; }
    public string? Resolution { get; init; }
    public string? ResolvedValue { get; init; }
    public bool Reviewed { get; init; }
    public DateTime CreatedAt { get; init; }
}
