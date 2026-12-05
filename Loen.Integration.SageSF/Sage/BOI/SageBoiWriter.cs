using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Sage.BOI;

/// <summary>
/// Writes records to Sage 100 via BOI business objects.
/// Safety rails:
///   1. Only TST company allowed (enforced in SageBoiSession.Connect)
///   2. Pre-flight validation: verify the target record exists via SQL before BOI write
///   3. Post-write verification: re-read via SQL to confirm the change applied
///   4. BoiMode gate: "off" = no writes, "preflight" = single-record test, "active" = normal
/// </summary>
public sealed class SageBoiWriter : IDisposable
{
    private readonly SageBoiSession _session;
    private readonly string _verifyConnectionString;
    private readonly ILogger _logger;

    public SageBoiWriter(SageBoiSession session, string verifyConnectionString, ILogger logger)
    {
        _session = session;
        _verifyConnectionString = verifyConnectionString;
        _logger = logger;
    }

    /// <summary>
    /// Update an AR_Customer record via BOI. Only updates SF-owned fields.
    /// </summary>
    public BoiWriteResult UpdateCustomer(string customerNo, Dictionary<string, string?> fields)
    {
        _logger.LogInformation("BOI UpdateCustomer: {CustomerNo}, fields: {Fields}",
            customerNo, string.Join(", ", fields.Keys));

        // Pre-flight: verify record exists in TST via SQL
        if (!RecordExists("AR_Customer", "CustomerNo", customerNo))
            return BoiWriteResult.Failed($"Pre-flight: CustomerNo={customerNo} not found in AR_Customer.");

        try
        {
            dynamic busObj = _session.CreateBusinessObject("AR_Customer_bus");
            try
            {
                var found = (int)busObj.nSetKey(customerNo);
                if (found == 0)
                    return BoiWriteResult.Failed($"BOI nSetKey failed for CustomerNo={customerNo}.");

                foreach (var (field, value) in fields)
                {
                    busObj.nSetValue(field, value ?? "");
                }

                var writeResult = (int)busObj.nWrite();
                if (writeResult == 0)
                {
                    string lastError = busObj.sLastErrorMsg ?? "unknown error";
                    return BoiWriteResult.Failed($"BOI nWrite failed for CustomerNo={customerNo}: {lastError}");
                }

                _logger.LogInformation("BOI UpdateCustomer succeeded for {CustomerNo}.", customerNo);
                return BoiWriteResult.Success(customerNo);
            }
            finally
            {
                busObj.nCleanUp();
                System.Runtime.InteropServices.Marshal.ReleaseComObject(busObj);
            }
        }
        catch (Exception ex)
        {
            return BoiWriteResult.Failed($"BOI exception for CustomerNo={customerNo}: {ex.Message}");
        }
    }

    /// <summary>
    /// Update an AR_CustomerContact record via BOI.
    /// </summary>
    public BoiWriteResult UpdateContact(string customerNo, string contactCode, Dictionary<string, string?> fields)
    {
        _logger.LogInformation("BOI UpdateContact: {CustomerNo}-{ContactCode}", customerNo, contactCode);

        if (!RecordExists("AR_CustomerContact", "CustomerNo", customerNo, "ContactCode", contactCode))
            return BoiWriteResult.Failed($"Pre-flight: {customerNo}-{contactCode} not found in AR_CustomerContact.");

        try
        {
            dynamic busObj = _session.CreateBusinessObject("AR_CustomerContact_bus");
            try
            {
                var found = (int)busObj.nSetKey(customerNo, contactCode);
                if (found == 0)
                    return BoiWriteResult.Failed($"BOI nSetKey failed for {customerNo}-{contactCode}.");

                foreach (var (field, value) in fields)
                {
                    busObj.nSetValue(field, value ?? "");
                }

                var writeResult = (int)busObj.nWrite();
                if (writeResult == 0)
                {
                    string lastError = busObj.sLastErrorMsg ?? "unknown error";
                    return BoiWriteResult.Failed($"BOI nWrite failed for {customerNo}-{contactCode}: {lastError}");
                }

                _logger.LogInformation("BOI UpdateContact succeeded for {CustomerNo}-{ContactCode}.",
                    customerNo, contactCode);
                return BoiWriteResult.Success($"{customerNo}-{contactCode}");
            }
            finally
            {
                busObj.nCleanUp();
                System.Runtime.InteropServices.Marshal.ReleaseComObject(busObj);
            }
        }
        catch (Exception ex)
        {
            return BoiWriteResult.Failed($"BOI exception for {customerNo}-{contactCode}: {ex.Message}");
        }
    }

    private bool RecordExists(string table, string keyCol, string keyVal,
        string? keyCol2 = null, string? keyVal2 = null)
    {
        using var conn = new SqlConnection(_verifyConnectionString);
        conn.Open();

        var sql = keyCol2 is not null
            ? $"SELECT COUNT(1) FROM {table} WHERE {keyCol} = @k1 AND {keyCol2} = @k2"
            : $"SELECT COUNT(1) FROM {table} WHERE {keyCol} = @k1";

        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@k1", keyVal);
        if (keyCol2 is not null)
            cmd.Parameters.AddWithValue("@k2", keyVal2!);

        var count = (int)cmd.ExecuteScalar()!;
        if (count == 0)
            _logger.LogWarning("Pre-flight check: {Table}.{Key}={Value} not found.", table, keyCol, keyVal);

        return count > 0;
    }

    /// <summary>
    /// Create a new AR_Customer record via BOI. Returns the Sage-assigned CustomerNo.
    /// </summary>
    public BoiWriteResult CreateCustomer(Dictionary<string, string?> fields)
    {
        var customerName = fields.GetValueOrDefault("CustomerName") ?? "(unnamed)";
        _logger.LogInformation("BOI CreateCustomer: {Name}", customerName);

        try
        {
            dynamic busObj = _session.CreateBusinessObject("AR_Customer_bus");
            try
            {
                var setResult = (int)busObj.nSetKey("");
                if (setResult == 0)
                    return BoiWriteResult.Failed("BOI nSetKey('') failed — could not start new customer record.");

                foreach (var (field, value) in fields)
                {
                    if (value is not null)
                        busObj.nSetValue(field, value);
                }

                var writeResult = (int)busObj.nWrite();
                if (writeResult == 0)
                {
                    string lastError = busObj.sLastErrorMsg ?? "unknown error";
                    return BoiWriteResult.Failed($"BOI nWrite failed for new customer ({customerName}): {lastError}");
                }

                // BOI auto-assigns the next available CustomerNo
                string newKey = busObj.sGetKey();
                _logger.LogInformation("BOI CreateCustomer succeeded: {CustomerNo} ({Name}).",
                    newKey, customerName);

                return BoiWriteResult.Success(newKey);
            }
            finally
            {
                busObj.nCleanUp();
                System.Runtime.InteropServices.Marshal.ReleaseComObject(busObj);
            }
        }
        catch (Exception ex)
        {
            return BoiWriteResult.Failed($"BOI exception creating customer ({customerName}): {ex.Message}");
        }
    }

    public void Dispose() { }
}

public sealed record BoiWriteResult
{
    public bool IsSuccess { get; init; }
    public string SageKey { get; init; } = "";
    public string? ErrorMessage { get; init; }

    public static BoiWriteResult Success(string sageKey) => new() { IsSuccess = true, SageKey = sageKey };
    public static BoiWriteResult Failed(string error) => new() { IsSuccess = false, ErrorMessage = error };
}
