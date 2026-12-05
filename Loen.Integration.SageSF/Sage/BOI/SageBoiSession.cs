using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Sage.BOI;

/// <summary>
/// Manages a Sage 100 BOI COM session via ProvideX.Script.
/// Must run on a machine with Sage 100 Workstation installed (LOEN-TS).
/// Thread-affinity: COM objects are STA — do not share across threads.
/// </summary>
public sealed class SageBoiSession : IDisposable
{
    private readonly ILogger _logger;
    private dynamic? _script;
    private dynamic? _session;
    private bool _disposed;

    public string CompanyCode { get; }
    public bool IsConnected => _session is not null;

    private SageBoiSession(dynamic script, dynamic session, string companyCode, ILogger logger)
    {
        _script = script;
        _session = session;
        CompanyCode = companyCode;
        _logger = logger;
    }

    public static SageBoiSession Connect(
        string homePath, string companyCode, string username, string password, ILogger logger)
    {
        // Safety: only TST company allowed in automated mode
        if (!companyCode.Equals("TST", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"BOI safety rail: only company 'TST' is allowed for automated writes. Got '{companyCode}'.");

        logger.LogInformation("Connecting to Sage 100 BOI — Company: {Company}, Home: {Home}", companyCode, homePath);

        var pvxType = Type.GetTypeFromProgID("ProvideX.Script")
            ?? throw new InvalidOperationException(
                "ProvideX.Script COM class not found. Sage 100 Workstation must be installed.");

        dynamic script = Activator.CreateInstance(pvxType)!;

        try
        {
            script.Init(homePath);
            var sessionResult = script.NewObject("SY_Session");
            dynamic session = sessionResult;

            var setUser = (int)session.nSetUser(username, password);
            if (setUser == 0)
                throw new InvalidOperationException($"BOI login failed for user '{username}'.");

            var setCompany = (int)session.nSetCompany(companyCode);
            if (setCompany == 0)
                throw new InvalidOperationException($"BOI could not set company '{companyCode}'.");

            var setDate = (int)session.nSetDate(companyCode, DateTime.Today.ToString("yyyyMMdd"));
            if (setDate == 0)
                logger.LogWarning("BOI nSetDate returned 0 — non-fatal, continuing.");

            var setModule = (int)session.nSetModule("A/R");
            if (setModule == 0)
                throw new InvalidOperationException("BOI could not set module A/R.");

            logger.LogInformation("BOI session connected to company {Company}.", companyCode);
            return new SageBoiSession(script, session, companyCode, logger);
        }
        catch
        {
            Marshal.ReleaseComObject(script);
            throw;
        }
    }

    public dynamic CreateBusinessObject(string busObjName)
    {
        if (_session is null) throw new ObjectDisposedException(nameof(SageBoiSession));
        return _script!.NewObject(busObjName, _session);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_session is not null)
            {
                _session.nCleanUp();
                Marshal.ReleaseComObject(_session);
                _session = null;
            }
            if (_script is not null)
            {
                Marshal.ReleaseComObject(_script);
                _script = null;
            }
            _logger.LogInformation("BOI session disposed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disposing BOI session.");
        }
    }
}
