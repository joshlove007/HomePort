using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;

namespace HomePort.Tests;

/// <summary>The admin form conventions: units in words, the unsaved-changes bar and outlined inputs everywhere.</summary>
public sealed class AdminFormsTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminFormsTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(999)]
    [InlineData(1000)]
    [InlineData(1500)]
    [InlineData(59_999)]
    [InlineData(60_000)]
    [InlineData(90_000)]
    [InlineData(3_600_000)]
    [InlineData(5_400_000)]
    [InlineData(int.MaxValue)]
    [InlineData(-5000)]
    public void Milliseconds_survive_being_shown_in_words(int milliseconds)
    {
        var (amount, unit) = Durations.FromMilliseconds(milliseconds);

        Assert.Equal(milliseconds, Durations.ToMilliseconds(amount, unit));
    }

    [Theory]
    [InlineData(60_000, 1, "Minutes")]
    [InlineData(90_000, 90, "Seconds")]
    [InlineData(1500, 1.5, "Seconds")]
    [InlineData(7_200_000, 2, "Hours")]
    [InlineData(0, 0, "Seconds")]
    public void A_duration_is_shown_in_the_largest_unit_that_holds_it_exactly(int milliseconds, double amount, string unit) =>
        Assert.Equal(((decimal)amount, Enum.Parse<DurationUnit>(unit)), Durations.FromMilliseconds(milliseconds));

    [Fact]
    public void A_typed_duration_becomes_milliseconds()
    {
        Assert.Equal(300_000, Durations.ToMilliseconds(5, DurationUnit.Minutes));
        Assert.Equal(1235, Durations.ToMilliseconds(1.2345m, DurationUnit.Seconds));
        Assert.Equal(int.MaxValue, Durations.ToMilliseconds(10_000, DurationUnit.Hours));
    }

    [Theory]
    [InlineData("Seconds")]
    [InlineData("Minutes")]
    [InlineData("Hours")]
    public void Typing_a_huge_duration_stops_at_the_largest_one_instead_of_overflowing(string unitName)
    {
        var unit = Enum.Parse<DurationUnit>(unitName);
        const decimal huge = 99_999_999_999_999_999_999_999m;

        var (amount, milliseconds) = Durations.Edit(huge, unit);

        Assert.Equal(Durations.MaxAmount(unit), amount);
        Assert.InRange(milliseconds, int.MaxValue - (int)unit, int.MaxValue);
        Assert.Equal(int.MaxValue, Durations.ToMilliseconds(huge, unit));
        Assert.Equal(int.MinValue, Durations.ToMilliseconds(-huge, unit));
        Assert.Equal(int.MaxValue, Durations.ToMilliseconds(decimal.MaxValue, unit));
    }

    [Fact]
    public void Switching_to_a_larger_unit_keeps_the_number_only_as_far_as_it_fits()
    {
        // 2,000,000 seconds is fine; 2,000,000 hours isn't.
        var (seconds, stored) = Durations.Edit(2_000_000, DurationUnit.Seconds);
        Assert.Equal((2_000_000m, 2_000_000_000), (seconds, stored));

        var (hours, milliseconds) = Durations.Edit(seconds, DurationUnit.Hours);

        Assert.Equal(596.523m, hours);
        Assert.Equal(2_147_482_800, milliseconds);
        // What the field then shows is what's stored, so it isn't re-split.
        Assert.Equal(milliseconds, Durations.ToMilliseconds(hours, DurationUnit.Hours));
    }

    [Fact]
    public void A_refresh_is_said_in_words_and_stored_in_whole_seconds_up_to_a_day()
    {
        Assert.Equal(["1 minute", "90 seconds", "1 hour", "load once"], [RefreshField.InWords(60), RefreshField.InWords(90), RefreshField.InWords(3600), RefreshField.InWords(0)]);
        Assert.Equal((1.5m, 90), RefreshField.Edit(1.5m, DurationUnit.Minutes));
        Assert.Equal((24m, 86_400), RefreshField.Edit(100, DurationUnit.Hours));
        Assert.Equal((0m, 0), RefreshField.Edit(-3, DurationUnit.Seconds));
    }

    [Fact]
    public void A_form_is_dirty_only_after_a_change_and_discard_puts_back_what_was_saved()
    {
        var snapshot = new FormSnapshot();
        var form = new SigninForm(new SigninSettings { LockoutMs = 60_000, Title = "Welcome" }, new LdapSettings { Hosts = ["ldaps://dc1.example.test"] }, "***Secure***");
        Assert.False(snapshot.IsDirty(form));

        snapshot.Take(form);
        Assert.False(snapshot.IsDirty(form));

        form.Signin.LockoutMs = 300_000;
        form.Ldap.Hosts.Add("ldaps://dc2.example.test");
        Assert.True(snapshot.IsDirty(form));

        var restored = snapshot.Restore<SigninForm>();
        Assert.False(snapshot.IsDirty(restored));
        Assert.Equal(60_000, restored.Signin.LockoutMs);
        Assert.Equal("Welcome", restored.Signin.Title);
        Assert.Equal(["ldaps://dc1.example.test"], restored.Ldap.Hosts);
        // Computed properties (LockoutLength, IsConfigured) are read back as nothing, not as extra settings to save.
        Assert.True(restored.Signin.Other is null || restored.Signin.Other.Count == 0);
        Assert.True(restored.Ldap.Other is null || restored.Ldap.Other.Count == 0);
    }

    [Fact]
    public void Edits_made_while_saving_stay_unsaved()
    {
        var snapshot = new FormSnapshot();
        var live = new SigninForm(new SigninSettings { Title = "Before" }, new LdapSettings(), null);
        snapshot.Take(live);
        live.Signin.Title = "Submitted";

        // What SigninSettingsPage.SaveAsync does: write a copy of the form as submitted, then take that copy.
        var submitted = FormSnapshot.Copy(live);
        live.Signin.Title = "Typed during the save";
        snapshot.Take(submitted);

        Assert.Equal("Submitted", submitted.Signin.Title);
        Assert.True(snapshot.IsDirty(live));
        Assert.Equal("Submitted", snapshot.Restore<SigninForm>().Signin.Title);
    }

    [Fact]
    public void A_gate_reload_for_another_change_keeps_settings_typed_but_not_saved()
    {
        var card = new GateSettingsEdit();
        card.Load(new GateSettings { LanNetworks = ["192.168.0.0/24"] }, keepEdits: true);
        Assert.False(card.IsDirty);

        // LAN networks typed (also while the database is read: Load reads the card when it runs), then "Turn on" saves
        // the gate on with the saved networks and the page reloads.
        card.Lan = "192.168.0.0/24\n10.0.0.0/8";
        card.Load(new GateSettings { ProxyEnabled = true, LanNetworks = ["192.168.0.0/24"] }, keepEdits: true);

        Assert.Equal("192.168.0.0/24\n10.0.0.0/8", card.Lan);
        // The switch wasn't touched, so it shows what was just saved: on.
        Assert.True(card.ProxyEnabled);
        Assert.True(card.SavedProxyEnabled);
        Assert.True(card.IsDirty);

        // Discard (or Save) replaces what was typed with what is saved.
        card.Load(new GateSettings { ProxyEnabled = true, LanNetworks = ["172.16.0.0/12"] }, keepEdits: false);
        Assert.Equal("172.16.0.0/12", card.Lan);
        Assert.False(card.IsDirty);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Leaving_asks_first_while_the_bar_or_another_part_of_the_page_has_unsaved_edits(bool dirty, bool otherUnsaved, bool asks)
    {
        var scripts = new RecordingScripts();
        var dialogs = DispatchProxy.Create<IDialogService, KeepEditingDialogs>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices();
        services.AddSingleton(dialogs);
        services.AddSingleton<NavigationManager, TestNavigation>();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(scripts);
        await using var provider = services.BuildServiceProvider();
        var navigation = (TestNavigation)provider.GetRequiredService<NavigationManager>();
        using var renderer = new LiveRenderer(provider);

        await renderer.RenderAsync<UnsavedChangesBar>(new Dictionary<string, object?>
        {
            [nameof(UnsavedChangesBar.Dirty)] = dirty,
            [nameof(UnsavedChangesBar.OtherUnsaved)] = otherUnsaved,
        });
        var leaves = await renderer.Dispatcher.InvokeAsync(() => navigation.TryLeaveAsync("http://localhost/admin/users").AsTask());

        // Reload, Back out of the site and closing the tab: the browser's own prompt. Links inside admin: the dialog.
        Assert.Equal(asks, scripts.Calls.Any(call => call.Contains("enableNavigationPrompt", StringComparison.Ordinal)));
        Assert.Equal(!asks, leaves);
    }

    [Fact]
    public void A_setting_only_a_subclass_has_still_makes_the_form_dirty()
    {
        // DownloaderSettingsForm's snapshot: the settings field is declared as the base class but holds a torrent client.
        HomePort.Integrations.Downloaders.DownloaderSettings settings = new HomePort.Integrations.Deluge.DelugeSettings();
        object Snapshot() => new { _form = settings, _secret = "***Secure***", _refreshSeconds = 60 };
        var snapshot = new FormSnapshot();
        snapshot.Take(Snapshot());

        ((HomePort.Integrations.Downloaders.TorrentClientSettings)settings).HideSeeding = true;
        Assert.True(snapshot.IsDirty(Snapshot()));

        ((HomePort.Integrations.Downloaders.TorrentClientSettings)settings).HideSeeding = false;
        // HideStatus starts on for Deluge.
        ((HomePort.Integrations.Deluge.DelugeSettings)settings).HideStatus = false;
        Assert.True(snapshot.IsDirty(Snapshot()));
    }

    [Fact]
    public async Task User_attributes_check_every_changed_source_first_and_save_them_together()
    {
        static UserAttributesSection.SourceMapping Source(string key, string title, bool directory, string displayName) =>
            new(key, title, directory, CanUseGraph: false, new HomePort.Web.Users.Identity.IdentityMapping { DisplayName = displayName });

        // A later card with a problem stops the whole save before anything is written or reloaded.
        var problem = UserAttributesSection.Problem([Source("keycloak", "Keycloak", false, "name"), Source("ldap", "Directory (LDAP)", true, "userPassword")]);
        Assert.StartsWith("Directory (LDAP): 'userPassword' can't be used", problem, StringComparison.Ordinal);

        List<UserAttributesSection.SourceMapping> changed = [Source("keycloak", "Keycloak", false, "nickname"), Source("authentik", "Authentik", false, "given_name")];
        Assert.Null(UserAttributesSection.Problem(changed));
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var error = await HomePort.Web.Admin.AdminWrite.RunAsync(db, () => UserAttributesSection.SaveAsync(
            scope.ServiceProvider, new CurrentUser(null, "api", GroupLevels.Admin, null), TimeProvider.System, changed, Confirmed.Done), Ct);

        Assert.Null(error);
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        Assert.Equal("nickname", (await store.GetAsync<HomePort.Web.Auth.Oidc.OidcProviderSettings>("oidc.keycloak", Ct)).Attributes.DisplayName);
        Assert.Equal("given_name", (await store.GetAsync<HomePort.Web.Auth.Oidc.OidcProviderSettings>("oidc.authentik", Ct)).Attributes.DisplayName);
    }

    [Fact]
    public void Every_text_and_number_field_on_a_page_with_the_unsaved_changes_bar_updates_as_you_type()
    {
        // Deferred binding only updates the form on blur: the bar wouldn't show while someone types, and closing the tab
        // mid-word would skip the warning. Pages with the bar count, and every component they're built from (forms,
        // cards, DurationField), found by the tags they use.
        var web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web");
        var sources = Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToLookup(Path.GetFileNameWithoutExtension, File.ReadAllText);
        var pending = new Stack<string>(sources.Where(source => source.Any(text => text.Contains("<UnsavedChangesBar", StringComparison.Ordinal))).Select(source => source.Key!));
        var scanned = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var name))
        {
            if (!scanned.Add(name))
            {
                continue;
            }

            foreach (var tag in sources[name].SelectMany(text => Regex.Matches(text, @"(?<![\w.])<([A-Z]\w+)")).Select(match => match.Groups[1].Value))
            {
                if (sources.Contains(tag))
                {
                    pending.Push(tag);
                }
            }
        }

        // The calendar's settings page is being reworked on its own branch; it joins once that lands.
        scanned.Remove("CalendarSettingsPage");
        var deferred = scanned
            .SelectMany(name => sources[name].SelectMany(text => Regex.Matches(text, "<Mud(?:TextField|NumericField)\\b(?:[^>\"]|\"[^\"]*\")*>"))
                // Immediate="false" is a deliberate choice for a field outside the form that acts when it's left (the audit filters).
                .Where(field => !Regex.IsMatch(field.Value, "\\bImmediate=\""))
                .Select(field => $"{name}: {Regex.Replace(field.Value, "\\s+", " ")[..Math.Min(100, field.Value.Length)]}"))
            .ToList();

        Assert.Contains("EmailSettingsPage", scanned);
        Assert.Contains("DownloaderSettingsForm", scanned);
        Assert.Contains("DurationField", scanned);
        Assert.Empty(deferred);
    }

    [Fact]
    public void Every_form_that_asks_to_confirm_its_you_waits_for_it_and_takes_enter()
    {
        var web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web", "Components");
        var asking = 0;
        foreach (var path in Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories).Where(path => Path.GetFileName(path) != "StepUpField.razor"))
        {
            var text = File.ReadAllText(path);
            foreach (Match field in Regex.Matches(text, @"<StepUpField\b[\s\S]*?/>"))
            {
                asking++;
                var ready = Regex.Match(field.Value, "@bind-Ready=\"(\\w+)\"").Groups[1].Value;
                Assert.True(ready.Length > 0 && Regex.IsMatch(text, $@"(Disabled|CanSave)=""[^\n]*\b{ready}\b") || Regex.IsMatch(text, $@"Can\w+ => [^\n]*\b{ready}\b"),
                    $"{Path.GetFileName(path)}: a tick or code in {ready} that no button waits for");
                Assert.True(field.Value.Contains("OnEnter=", StringComparison.Ordinal), $"{Path.GetFileName(path)}: Enter does nothing in the code field for {ready}");
            }
        }

        Assert.True(asking > 20, $"Only {asking} found");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }
    [Fact]
    public async Task The_unsaved_changes_bar_only_shows_while_the_form_is_dirty()
    {
        var clean = await RenderBarAsync(dirty: false);
        var dirty = await RenderBarAsync(dirty: true);

        Assert.DoesNotContain("hp-unsaved", clean, StringComparison.Ordinal);
        Assert.Contains("Unsaved changes", dirty, StringComparison.Ordinal);
        Assert.Contains("Discard", dirty, StringComparison.Ordinal);
        Assert.Contains("Save", dirty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/admin/signin")]
    [InlineData("/admin/portal")]
    [InlineData("/admin/profiles")]
    [InlineData("/admin/backups")]
    public async Task Settings_pages_open_without_unsaved_changes_and_with_outlined_inputs(string path)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"forms-{path.Replace('/', '-')}", GroupLevels.Admin));

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("hp-unsaved", html, StringComparison.Ordinal);
        Assert.Contains("mud-input-outlined", html, StringComparison.Ordinal);
        Assert.Contains("mud-input-margin-dense", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mud-input-underline", html, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_directory_test_says_which_name_the_directory_was_given()
    {
        Assert.Contains("\"casey\", just as typed", SigninSettingsPage.NameHint(new LdapSettings(), "casey"), StringComparison.Ordinal);
        Assert.Contains("\"casey@example.com\". If that isn't", SigninSettingsPage.NameHint(new LdapSettings { UserSuffix = "@example.com" }, "casey"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_lockout_is_shown_in_minutes_and_stored_in_milliseconds()
    {
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(SigninSettings.Section, new SigninSettings { LockoutMs = 120_000 }, Ct));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("forms-lockout", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/signin", UriKind.Relative), Ct);

        Assert.Contains("Lockout", html, StringComparison.Ordinal);
        Assert.Contains("minutes", html, StringComparison.Ordinal);
        Assert.DoesNotContain("milliseconds", html, StringComparison.Ordinal);
    }

    private static async Task<string> RenderBarAsync(bool dirty)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices();
        services.AddSingleton<NavigationManager, TestNavigation>();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime, NoScripts>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(UnsavedChangesBar.Dirty)] = dirty });
            return (await renderer.RenderComponentAsync<UnsavedChangesBar>(parameters)).ToHtmlString();
        });
    }

    internal sealed record SigninForm(SigninSettings Signin, LdapSettings Ldap, string? BindPassword);

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/admin/portal");

        /// <summary>A link inside the app was followed: true when every navigation lock lets it go ahead.</summary>
        public ValueTask<bool> TryLeaveAsync(string uri) => NotifyLocationChangingAsync(uri, null, isNavigationIntercepted: true);

        // In a browser this tells the page script to ask before following links; here the handlers are asked directly.
        protected override void SetNavigationLockState(bool value)
        {
        }
    }

#pragma warning disable BL0016 // The fake browser itself, not a call into one.
    // The browser side of the navigation lock: records what it was asked to do.
    private sealed class RecordingScripts : Microsoft.JSInterop.IJSRuntime
    {
        public List<string> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => Record<TValue>(identifier);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => Record<TValue>(identifier);

        private ValueTask<TValue> Record<TValue>(string identifier)
        {
            Calls.Add(identifier);
            return ValueTask.FromResult(default(TValue)!);
        }
    }
#pragma warning restore BL0016

    /// <summary>Dialogs where the person always picks "Keep editing" (the message box's cancel).</summary>
    public class KeepEditingDialogs : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IDialogService.ShowMessageBoxAsync) ? Task.FromResult<bool?>(null) : null;
    }

#pragma warning disable BL0006 // A renderer of its own, so after-render work (the navigation lock) runs as in a browser.
    private sealed class LiveRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task RenderAsync<TComponent>(Dictionary<string, object?> parameters)
            where TComponent : IComponent =>
            Dispatcher.InvokeAsync(() => RenderRootComponentAsync(AssignRootComponentId(InstantiateComponent(typeof(TComponent))), ParameterView.FromDictionary(parameters)));

        protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006

    // Rendering to HTML runs no scripts; the navigation lock only asks the browser once it's interactive.
    private sealed class NoScripts : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("No browser.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new InvalidOperationException("No browser.");
    }
}
