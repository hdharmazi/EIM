using Microsoft.Data.SqlClient;

namespace Loen.Integration.SageSF.Sage;

/// <summary>
/// Reads delta records from Sage SQL tables using DateUpdated + TimeUpdated timestamps.
/// Queries via EIM_LNI_TEST synonyms (dev) or EIM_LNI/MAS_LNI (prod).
/// </summary>
public sealed class SageReader : IDisposable
{
    private readonly string _connectionString;

    public SageReader(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadCustomerDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                CustomerNo, CustomerName, AddressLine1, AddressLine2, City,
                State, ZipCode, CountryCode, TelephoneNo, FaxNo, EmailAddress,
                URLAddress, CustomerType, PriceLevel, SalespersonNo,
                TermsCode, CreditLimit, TaxSchedule, PrimaryShipToCode,
                CustomerStatus, DateUpdated, TimeUpdated
            FROM AR_Customer
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadItemDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                ItemCode, ItemCodeDesc, ItemType, ProductLine, ProductType,
                Category1, Category2, Category3, Category4,
                StandardUnitOfMeasure, StandardUnitPrice, AverageUnitCost,
                InactiveItem, DateUpdated, TimeUpdated
            FROM CI_Item
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadOrderHeaderDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                SalesOrderNo, OrderDate, OrderType, OrderStatus, ShipExpireDate,
                ARDivisionNo, CustomerNo, BillToName,
                ShipToCode, ShipToName,
                ShipVia, WarehouseCode, TermsCode, TaxSchedule,
                SalespersonNo, DiscountAmt, TaxableAmt, NonTaxableAmt,
                SalesTaxAmt, FreightAmt, CustomerPONo,
                DateUpdated, TimeUpdated
            FROM SO_SalesOrderHeader
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadOrderDetailAsync(
        string salesOrderNo, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                SalesOrderNo, LineKey, ItemCode, ItemCodeDesc,
                QuantityOrdered, QuantityShipped, QuantityBackordered,
                UnitPrice, UnitCost, ExtensionAmt,
                WarehouseCode, UnitOfMeasure
            FROM SO_SalesOrderDetail
            WHERE SalesOrderNo = @OrderNo
            ORDER BY LineKey
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("@OrderNo", salesOrderNo);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var results = new List<Dictionary<string, object?>>();

        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            results.Add(row);
        }

        return results;
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadShipToDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                CustomerNo, ShipToCode, ShipToName,
                ShipToAddress1, ShipToAddress2, ShipToAddress3,
                ShipToCity, ShipToState, ShipToZipCode, ShipToCountryCode,
                TelephoneNo, FaxNo, EmailAddress, SalespersonNo, WarehouseCode,
                DateUpdated, TimeUpdated
            FROM SO_ShipToAddress
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadInvoiceHeaderDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                InvoiceNo, InvoiceDate, InvoiceType, SalesOrderNo,
                CustomerNo, BillToName,
                ShipToCode, ShipToName, ShipDate,
                TermsCode, TaxSchedule, SalespersonNo, WarehouseCode,
                TaxableAmt, NonTaxableAmt, SalesTaxAmt, DiscountAmt,
                FreightAmt, DepositAmt,
                DateUpdated, TimeUpdated
            FROM SO_InvoiceHeader
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadContactDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                CustomerNo, ContactCode, ContactName, ContactTitle,
                EmailAddress, TelephoneNo1, TelephoneExt1,
                DateUpdated, TimeUpdated
            FROM AR_CustomerContact
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    private async Task<IReadOnlyList<Dictionary<string, object?>>> ExecuteDeltaQueryAsync(
        string sql, DateTime watermarkDate, decimal watermarkTime, CancellationToken ct)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("@d", watermarkDate.Date);
        cmd.Parameters.AddWithValue("@h", watermarkTime);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var results = new List<Dictionary<string, object?>>();

        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            results.Add(row);
        }

        return results;
    }

    // --- Lookup table fan-out queries (§5.4) ---

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadTermsCodeDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT TermsCode, TermsCodeDesc, DateUpdated, TimeUpdated
            FROM AR_TermsCode
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadSalespersonDeltaAsync(
        DateTime watermarkDate, decimal watermarkTime, CancellationToken ct = default)
    {
        const string sql = """
            SELECT SalespersonNo, SalespersonName, DateUpdated, TimeUpdated
            FROM AR_Salesperson
            WHERE DateUpdated > @d
               OR (DateUpdated = @d AND TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5)) >= @h)
            ORDER BY DateUpdated, TRY_CAST(NULLIF(TimeUpdated,'') AS decimal(9,5))
            """;

        return await ExecuteDeltaQueryAsync(sql, watermarkDate, watermarkTime, ct);
    }

    public async Task<IReadOnlyList<string>> ReadCustomersByTermsCodeAsync(
        string termsCode, CancellationToken ct = default)
    {
        const string sql = "SELECT CustomerNo FROM AR_Customer WHERE TermsCode = @Code";
        return await ReadKeysByCodeAsync(sql, termsCode, ct);
    }

    public async Task<IReadOnlyList<string>> ReadCustomersBySalespersonAsync(
        string salespersonNo, CancellationToken ct = default)
    {
        const string sql = "SELECT CustomerNo FROM AR_Customer WHERE SalespersonNo = @Code";
        return await ReadKeysByCodeAsync(sql, salespersonNo, ct);
    }

    private async Task<IReadOnlyList<string>> ReadKeysByCodeAsync(
        string sql, string code, CancellationToken ct)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("@Code", code);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var keys = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            var key = reader.GetString(0);
            if (!string.IsNullOrEmpty(key))
                keys.Add(key);
        }
        return keys;
    }

    // --- Full-key reads for reconciliation ---

    public async Task<HashSet<string>> ReadAllCustomerKeysAsync(CancellationToken ct = default)
    {
        return await ReadAllKeysAsync("SELECT CustomerNo FROM AR_Customer", ct);
    }

    public async Task<HashSet<string>> ReadAllContactKeysAsync(CancellationToken ct = default)
    {
        return await ReadAllKeysAsync(
            "SELECT CustomerNo + '-' + ContactCode FROM AR_CustomerContact", ct);
    }

    public async Task<HashSet<string>> ReadAllItemKeysAsync(CancellationToken ct = default)
    {
        return await ReadAllKeysAsync("SELECT ItemCode FROM CI_Item", ct);
    }

    public async Task<HashSet<string>> ReadAllOrderKeysAsync(CancellationToken ct = default)
    {
        return await ReadAllKeysAsync("SELECT SalesOrderNo FROM SO_SalesOrderHeader", ct);
    }

    public async Task<HashSet<string>> ReadAllShipToKeysAsync(CancellationToken ct = default)
    {
        return await ReadAllKeysAsync(
            "SELECT CustomerNo + '-' + ShipToCode FROM SO_ShipToAddress", ct);
    }

    public async Task<HashSet<string>> ReadAllInvoiceKeysAsync(CancellationToken ct = default)
    {
        return await ReadAllKeysAsync("SELECT InvoiceNo FROM SO_InvoiceHeader", ct);
    }

    private async Task<HashSet<string>> ReadAllKeysAsync(string sql, CancellationToken ct)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = new SqlCommand(sql, connection);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(ct))
        {
            var key = reader.GetString(0);
            if (!string.IsNullOrEmpty(key))
                keys.Add(key);
        }
        return keys;
    }

    public void Dispose() { }
}

public sealed class SageReaderFactory
{
    private readonly IConfiguration _config;

    public SageReaderFactory(IConfiguration config) => _config = config;

    public SageReader Create(string environment)
    {
        var connStr = _config.GetConnectionString($"Sage_{environment}")
            ?? throw new InvalidOperationException($"ConnectionStrings:Sage_{environment} is not configured.");
        return new SageReader(connStr);
    }
}
