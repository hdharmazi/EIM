namespace Loen.Integration.SageSF.Sage.BOI;

/// <summary>
/// BOI connection settings, read from appsettings Sage:BOI section.
/// </summary>
public sealed class SageBoiConfig
{
    public string HomePath { get; set; } = @"C:\Sage\Sage 100 Standard\MAS90";
    public string CompanyCode { get; set; } = "TST";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}
