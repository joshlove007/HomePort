namespace HomePort.Web.ApiTokens;

/// <summary>Scoped API tokens for scripts (see docs/api-tokens.md). Checked from the compat authentication.</summary>
internal static class ApiTokensSetup
{
    public static void AddHomePortApiTokens(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ApiTokenUsage>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ApiTokenUsage>());
    }
}
