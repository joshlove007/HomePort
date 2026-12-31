namespace HomePort.Web.Homepage.Widgets.CustomHtml;

/// <summary>
/// Organizr's eight custom HTML blocks (docs/spec/homepage.md, item 6), one widget each so every block has its own
/// switch, group and place on the homepage. The HTML is shown in an isolated frame (<see cref="CustomHtmlFrame"/>), and
/// only admins change it (<see cref="CustomHtmlAdmin"/>).
/// </summary>
public abstract partial class CustomHtmlWidget
{
    public const string SettingsPagePath = "/admin/homepage/customhtml";

    public const string Icon = "materialize::language-html5";

    /// <summary>Fits each block's frame to its content's height, up to the block's height setting.</summary>
    public const string ScriptPath = "js/widgets/customhtml.js";

    /// <summary>Which block, 1 to 8.</summary>
    protected abstract int Block { get; }

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var settings = await ReadSavedAsync(context);
        var title = settings.Title.Trim();
        return new
        {
            title,
            frame = CustomHtmlFrame.Url(context.Item.Type, settings),
            // A block whose scripts may not run is measured by a hidden copy that only runs HomePort's height script.
            sizer = settings.AllowScripts ? null : CustomHtmlFrame.SizerUrl(context.Item.Type, settings),
            height = settings.EffectiveHeight,
            frameTitle = title.Length > 0 ? title : $"Custom HTML {Block}",
        };
    }

    public override Task<bool> ReadsAppAsync(HomepageWidgetContext context) => Task.FromResult(false);

    /// <summary>Organizr's not_empty: a block without HTML isn't shown.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        string.IsNullOrWhiteSpace((await ReadSavedAsync(context)).Html) ? CustomHtmlSettings.KeyFor(Block) : null;

    // Every block shares the routes, so the first one maps them.
    public override void MapEndpoints(IEndpointRouteBuilder app)
    {
        if (Block == 1)
        {
            CustomHtmlFrame.Map(app);
        }
    }

    /// <summary>The block's settings as the gate read them (<see cref="HomepageWidgetContext.SnapshotAsync"/>).</summary>
    internal static Task<CustomHtmlSettings> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => context.GetSettingsAsync<CustomHtmlSettings>());
}

[HomepageWidget("customhtml01", "Custom HTML 1", Order = 1, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML01Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml01Widget : CustomHtmlWidget
{
    protected override int Block => 1;
}

[HomepageWidget("customhtml02", "Custom HTML 2", Order = 2, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML02Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml02Widget : CustomHtmlWidget
{
    protected override int Block => 2;
}

[HomepageWidget("customhtml03", "Custom HTML 3", Order = 32, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML03Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml03Widget : CustomHtmlWidget
{
    protected override int Block => 3;
}

[HomepageWidget("customhtml04", "Custom HTML 4", Order = 33, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML04Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml04Widget : CustomHtmlWidget
{
    protected override int Block => 4;
}

[HomepageWidget("customhtml05", "Custom HTML 5", Order = 34, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML05Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml05Widget : CustomHtmlWidget
{
    protected override int Block => 5;
}

[HomepageWidget("customhtml06", "Custom HTML 6", Order = 35, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML06Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml06Widget : CustomHtmlWidget
{
    protected override int Block => 6;
}

[HomepageWidget("customhtml07", "Custom HTML 7", Order = 36, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML07Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml07Widget : CustomHtmlWidget
{
    protected override int Block => 7;
}

[HomepageWidget("customhtml08", "Custom HTML 8", Order = 37, RefreshSeconds = 0, EnabledKey = "homepageCustomHTML08Enabled",
    SettingsPage = CustomHtmlWidget.SettingsPagePath, Icon = CustomHtmlWidget.Icon, Script = CustomHtmlWidget.ScriptPath, Description = "Your own HTML block, shown in an isolated frame.")]
public sealed class CustomHtml08Widget : CustomHtmlWidget
{
    protected override int Block => 8;
}
