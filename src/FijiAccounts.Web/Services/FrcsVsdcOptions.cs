namespace FijiAccounts.Web.Services;

public sealed class FrcsVsdcOptions
{
    public const string SectionName = "FrcsVms";

    public bool Enabled { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 30;
    public string AcceptLanguage { get; set; } = "en-US";
    public List<string> AllowedHosts { get; set; } = ["vsdc.sandbox.vms.frcs.org.fj"];
    public Dictionary<string, FrcsVsdcCredentialOptions> Credentials { get; set; } = [];
}

public sealed class FrcsVsdcCredentialOptions
{
    public string? CertificatePath { get; set; }
    public string? CertificatePassword { get; set; }
    public string? Pac { get; set; }
}

