namespace HomePort.Web.Users.Identity;

/// <summary>
/// Identity attributes (display name, principal name, other email addresses) from the directory and single sign-on:
/// sync at sign-in (called by the sign-in flows), the scheduled directory refresh (run with the directory photo refresh)
/// and the admin page <c>Components/Admin/UserAttributesSection.razor</c>.
/// </summary>
internal static class IdentitySetup
{
    public static void AddHomePortIdentity(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IdentityPreviews>();
        builder.Services.AddSingleton<DirectoryAttributeRefresh>();
    }
}
