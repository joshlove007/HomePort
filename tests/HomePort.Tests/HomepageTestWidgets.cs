using System.Collections.Concurrent;
using HomePort.Web.Homepage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HomePort.Tests;

/// <summary>Widgets that exist only in tests. Ids are their type names so the tests can count calls per image.</summary>
[HomepageWidget("test-art", "Test art", EnabledKey = "homepageTestArtEnabled", Order = 5)]
internal sealed class TestArtWidget : HomepageWidgetComponent
{
    /// <summary>Upstream calls per requested image.</summary>
    public static ConcurrentDictionary<string, int> Calls { get; } = new();

    public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5];

    /// <summary>Size of the "big..." images: over a 1 MB cache, under the 10 MB per-image limit.</summary>
    public const int BigImageBytes = 2 * 1024 * 1024;

    public sealed class Settings
    {
        public string Url { get; set; } = string.Empty;
    }

    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(new { art = true });

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        string.IsNullOrEmpty((await context.GetSettingsAsync<Settings>()).Url) ? "testURL" : null;

    public override Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context)
    {
        Calls.AddOrUpdate(request.Image, 1, (_, count) => count + 1);
        return request.Image switch
        {
            _ when request.Image.StartsWith("html", StringComparison.Ordinal) => Task.FromResult<byte[]?>("<html><script>alert(1)</script>"u8.ToArray()),
            _ when request.Image.StartsWith("down", StringComparison.Ordinal) => throw new HttpRequestException("upstream down"),
            _ when request.Image.StartsWith("big", StringComparison.Ordinal) => Task.FromResult<byte[]?>([.. Jpeg, .. new byte[BigImageBytes - Jpeg.Length]]),
            _ => Task.FromResult<byte[]?>([.. Jpeg, (byte)request.Width]),
        };
    }

    public static HomepageWidgets Catalog() => HomepageWidgets.Discover([.. typeof(HomepageWidgets).Assembly.GetTypes(), typeof(TestArtWidget)]);
}

/// <summary>A widget whose app answers something it can't parse, with a token in the exception text.</summary>
[HomepageWidget("test-broken", "Test broken")]
internal sealed class TestBrokenWidget : HomepageWidgetComponent
{
    public const string SecretInMessage = "http://app.test/api?apikey=synthetic-secret-123";

    public override Task<object?> LoadAsync(HomepageWidgetContext context) => throw new ArgumentException($"Duplicate key in {SecretInMessage}");

    public override Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context) =>
        throw new InvalidDataException($"Corrupt gzip from {SecretInMessage}");

    public const string NativePath = "/homepage/test-broken/extra";
    public const string CompatPath = "/api/v2/homepage/test-broken/data";

    public override void MapEndpoints(IEndpointRouteBuilder app) =>
        app.MapGet(NativePath, IResult () => throw new OverflowException($"Overflow in {SecretInMessage}")).WithWidgetErrors("test-broken");

    public override void MapCompat(RouteGroupBuilder api) =>
        api.MapGet("/homepage/test-broken/data", IResult () => throw new ArgumentException($"Duplicate key in {SecretInMessage}")).WithWidgetErrors("test-broken");

    public static HomepageWidgets Catalog() => HomepageWidgets.Discover([.. typeof(HomepageWidgets).Assembly.GetTypes(), typeof(TestBrokenWidget)]);
}

/// <summary>An artwork widget that refuses some images, and re-checks cached copies against the same rule.</summary>
[HomepageWidget("test-guarded", "Test guarded")]
internal sealed class TestGuardedArtWidget : HomepageWidgetComponent
{
    /// <summary>Images the caller may not have; reset per test by using unique names.</summary>
    public static ConcurrentDictionary<string, bool> Refused { get; } = new();

    /// <summary>Images whose app is down.</summary>
    public static ConcurrentDictionary<string, bool> Down { get; } = new();

    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);

    public override Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context) =>
        Refused.ContainsKey(request.Image) ? throw new HomepageImageRefusedException()
        : Down.ContainsKey(request.Image) ? throw new HttpRequestException("down")
        : Task.FromResult<byte[]?>(TestArtWidget.Jpeg);

    public override Task<bool> CanServeCachedImageAsync(HomepageImageRequest request, HomepageWidgetContext context) =>
        Task.FromResult(!Refused.ContainsKey(request.Image));

    public static HomepageWidgets Catalog() => HomepageWidgets.Discover([.. typeof(HomepageWidgets).Assembly.GetTypes(), typeof(TestGuardedArtWidget)]);
}

/// <summary>A widget with its own data route, as a separately refreshing data-hp-src region would use.</summary>
[HomepageWidget("test-region", "Test region")]
internal sealed class TestRegionWidget : HomepageWidgetComponent
{
    public const string RegionPath = "/homepage/test-region/now-playing";

    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);

    public override void MapEndpoints(IEndpointRouteBuilder app) =>
        app.MapGet(RegionPath, () => Results.Json(new { playing = true })).RequireHomepageHeader();

    public static HomepageWidgets Catalog() => HomepageWidgets.Discover([.. typeof(HomepageWidgets).Assembly.GetTypes(), typeof(TestRegionWidget)]);
}

[HomepageWidget("alpha", "Alpha")]
internal sealed class AlphaWidget : HomepageWidgetComponent
{
    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);
}

[HomepageWidget("beta", "Beta")]
internal sealed class BetaWidget : HomepageWidgetComponent
{
    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);
}

[HomepageWidget("gamma", "Gamma")]
internal sealed class GammaWidget : HomepageWidgetComponent
{
    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);
}

[HomepageWidget("delta", "Delta")]
internal sealed class DeltaWidget : HomepageWidgetComponent
{
    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);
}

[HomepageWidget("alpha", "Another alpha")]
internal sealed class DuplicateAlphaWidget : HomepageWidgetComponent
{
    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);
}

[HomepageWidget("Bad Type", "Bad")]
internal sealed class BadTypeWidget : HomepageWidgetComponent
{
    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(null);
}
