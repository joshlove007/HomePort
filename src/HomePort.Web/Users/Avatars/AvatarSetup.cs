using HomePort.Web.Auth;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Profile pictures (docs/spec/auth-and-sso.md §8): sync at sign-in through a signed-in hook, the scheduled directory
/// refresh, the account page's upload and remove forms (<see cref="AvatarEndpoints"/>) and the admin settings page
/// (<c>Components/Admin/AvatarSettingsPage.razor</c>). Pictures are served by the existing <c>/images/avatars/</c> route.
/// </summary>
internal static class AvatarSetup
{
    public static void AddHomePortAvatars(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<AvatarFiles>();
        builder.Services.AddSingleton<AvatarSync>();
        builder.Services.AddHostedService<AvatarRefreshService>();
        builder.Services.AddHttpClient<AvatarHttp>(client =>
            {
                client.Timeout = AvatarHttp.Timeout;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectCallback = AvatarHttp.ConnectAsync,
                UseCookies = false,
                UseProxy = false,
            });

        builder.SignInHooks().OnSignedIn((signIn, cancellationToken) =>
            signIn.Http.RequestServices.GetRequiredService<AvatarSync>().OnSignedInAsync(signIn, cancellationToken));
    }
}
