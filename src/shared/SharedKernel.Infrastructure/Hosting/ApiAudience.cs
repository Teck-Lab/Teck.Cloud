namespace SharedKernel.Infrastructure.Hosting;

/// <summary>FastEndpoints tags used to select published gateway documents.</summary>
public static class ApiAudience
{
    /// <summary>Staff-facing operations.</summary>
    public const string Admin = "admin";

    /// <summary>Customer-facing operations.</summary>
    public const string Customer = "customer";
}
