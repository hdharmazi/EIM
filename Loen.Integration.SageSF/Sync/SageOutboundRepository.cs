using Microsoft.Data.SqlClient;
using System.Text.Json;

namespace Loen.Integration.SageSF.Sync;

public sealed class SageOutboundRepository
{
    private readonly string _connectionString;

    public SageOutboundRepository(IConfiguration config)
    {
        _connectionString = config.GetConnectionString("EIMDB")
            ?? throw new InvalidOperationException("ConnectionStrings:EIMDB is not configured.");
    }

    public async Task<int> InsertAsync(SageOutbound record, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO sage_outbound
                (entity, sage_key, sf_id, changes, base_sage_hash, status, created_by)
            OUTPUT INSERTED.id
            VALUES
                (@Entity, @SageKey, @SfId, @Changes, @BaseSageHash, @Status, @CreatedBy)
            """;

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@Entity", record.Entity);
        cmd.Parameters.AddWithValue("@SageKey", record.SageKey);
        cmd.Parameters.AddWithValue("@SfId", (object?)record.SfId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@Changes", (object?)record.Changes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@BaseSageHash", (object?)record.BaseSageHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@Status", record.Status);
        cmd.Parameters.AddWithValue("@CreatedBy", (object?)record.CreatedBy ?? DBNull.Value);

        await conn.OpenAsync(ct);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<SageOutbound>> GetPendingAsync(
        string entity, int limit = 50, CancellationToken ct = default)
    {
        const string sql = """
            SELECT TOP(@Limit) id, entity, sage_key, sf_id, changes,
                   base_sage_hash, status, boi_message,
                   created_at, modified_at, created_by, reviewed_by, reviewed_at
            FROM sage_outbound
            WHERE entity = @Entity AND status IN ('pending', 'approved')
            ORDER BY created_at
            """;

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@Limit", limit);
        cmd.Parameters.AddWithValue("@Entity", entity);

        await conn.OpenAsync(ct);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadListAsync(reader, ct);
    }

    public async Task UpdateStatusAsync(
        int id, string status, string? boiMessage = null, string? reviewedBy = null,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE sage_outbound
            SET status = @Status, boi_message = @BoiMessage,
                modified_at = GETUTCDATE(),
                reviewed_by = COALESCE(@ReviewedBy, reviewed_by),
                reviewed_at = CASE WHEN @ReviewedBy IS NOT NULL THEN GETUTCDATE() ELSE reviewed_at END
            WHERE id = @Id
            """;

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@Id", id);
        cmd.Parameters.AddWithValue("@Status", status);
        cmd.Parameters.AddWithValue("@BoiMessage", (object?)boiMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ReviewedBy", (object?)reviewedBy ?? DBNull.Value);

        await conn.OpenAsync(ct);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IReadOnlyList<SageOutbound>> ReadListAsync(
        SqlDataReader reader, CancellationToken ct)
    {
        var results = new List<SageOutbound>();
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SageOutbound
            {
                Id = reader.GetInt32(0),
                Entity = reader.GetString(1),
                SageKey = reader.GetString(2),
                SfId = reader["sf_id"] as string,
                Changes = reader["changes"] as string,
                BaseSageHash = reader["base_sage_hash"] as string,
                Status = reader.GetString(6),
                BoiMessage = reader["boi_message"] as string,
                CreatedAt = reader.GetDateTime(8),
                ModifiedAt = reader.GetDateTime(9),
                CreatedBy = reader["created_by"] as string,
                ReviewedBy = reader["reviewed_by"] as string,
                ReviewedAt = reader["reviewed_at"] as DateTime?,
            });
        }
        return results;
    }
}

public sealed class SageOutbound
{
    public int Id { get; init; }
    public required string Entity { get; init; }
    public required string SageKey { get; init; }
    public string? SfId { get; init; }
    public string? Changes { get; init; }
    public string? BaseSageHash { get; init; }
    public required string Status { get; init; }
    public string? BoiMessage { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime ModifiedAt { get; init; }
    public string? CreatedBy { get; init; }
    public string? ReviewedBy { get; init; }
    public DateTime? ReviewedAt { get; init; }
}
