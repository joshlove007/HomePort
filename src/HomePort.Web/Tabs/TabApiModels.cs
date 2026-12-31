using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Tabs;

/// <summary>
/// A tab as <c>/api/admin/v1/tabs</c> shows it, in words rather than Organizr's numbers, with its owner, its app address
/// on the gate (<see cref="GatedAppId"/>) and whether it's docked. The ETag covers everything but <see cref="Order"/>,
/// which any reorder renumbers and which only <c>PUT /tabs/order</c> changes.
/// </summary>
internal sealed record TabView(
    int Id, string Name, string? Url, string? LocalUrl, string? Image, int CategoryId, string Opens, int Group, int GroupMax, bool AddToAdmin,
    bool Enabled, bool Default, int Order, bool Ping, string? PingUrl, bool Preload, string Timeout, int TimeoutMs, string FrameSecurity,
    string? Sandbox, string? Allow, string? ReferrerPolicy, string Owner, string? OwnerRef, int? GatedAppId, bool Docked)
{
    [JsonIgnore]
    public string ETag => ETags.For(this with { Order = 0 });

    public static TabView From(Tab tab, int? gatedAppId, bool docked) => new(
        tab.Id, tab.Name, tab.Url, tab.LocalUrl, tab.Image, tab.CategoryId, OpensName(tab), tab.GroupId, tab.GroupIdMax, tab.AddToAdmin,
        tab.Enabled, tab.IsDefault, tab.Order, tab.Ping, tab.PingUrl, tab.Preload, tab.Timeout.ToString().ToLowerInvariant(), tab.TimeoutMs,
        FramePolicy.Label(tab.IframeSecurity).ToLowerInvariant(), tab.IframeSandbox, tab.IframeAllow, tab.IframeReferrerPolicy,
        ItemOwners.Name(tab.Owner), tab.OwnerRef, gatedAppId, docked);

    private static string OpensName(Tab tab) => tab.Type switch
    {
        TabType.Internal => "homeport-page",
        TabType.Iframe => "portal",
        _ => tab.SameWindow ? "this-window" : "new-window",
    };
}

/// <summary>
/// The body of <c>POST /tabs</c> and <c>PATCH /tabs/{id}</c>: the fields to set, in <see cref="TabView"/>'s words. A
/// field left out stays as it is; <c>null</c> or <c>""</c> clears a text field (the rules then say whether it may be
/// empty). <c>id</c>, <c>order</c>, <c>owner</c>, <c>gatedAppId</c> and <c>docked</c> can't be set.
/// </summary>
internal sealed class TabBody
{
    public string? Name { get; set; }
    public string? Url { get; set; }
    public string? LocalUrl { get; set; }
    public string? Image { get; set; }
    public int? CategoryId { get; set; }
    public string? Opens { get; set; }
    public JsonElement? Group { get; set; }
    public JsonElement? GroupMax { get; set; }
    public bool? AddToAdmin { get; set; }
    public bool? Enabled { get; set; }
    public bool? Default { get; set; }
    public bool? Ping { get; set; }
    public string? PingUrl { get; set; }
    public bool? Preload { get; set; }
    public string? Timeout { get; set; }
    public int? TimeoutMs { get; set; }
    public string? FrameSecurity { get; set; }
    public string? Sandbox { get; set; }
    public string? Allow { get; set; }
    public string? ReferrerPolicy { get; set; }
    public string? OwnerRef { get; set; }

    /// <summary>A signed-in person confirming it's them (<see cref="Auth.Oidc.SignInProof.ForCallAsync"/>); a token never needs it.</summary>
    public string? CurrentPassword { get; set; }

    public string? Code { get; set; }

    /// <summary>
    /// Copies the fields that were sent onto <paramref name="tab"/>. Returns what can't be read, by field; the tab rules
    /// (<see cref="TabRules"/>) check the result afterwards. <paramref name="groups"/> lets a group be given by name.
    /// </summary>
    public Dictionary<string, string[]> ApplyTo(Tab tab, HashSet<string> sent, IReadOnlyList<(int Id, string Name)> groups)
    {
        var errors = new Dictionary<string, string[]>();
        bool Has(string field) => sent.Contains(field);
        void Fail(string field, string message) => errors[field] = [message];

        void Text(string field, string? value, int limit, Action<string?> set, bool preserveEmpty = false)
        {
            if (!Has(field))
            {
                return;
            }

            var text = preserveEmpty && value is not null ? value.Trim() : string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (text?.Length > limit)
            {
                Fail(field, $"{field} is at most {limit} characters.");
                return;
            }

            set(text);
        }

        void Flag(string field, bool? value, Action<bool> set)
        {
            if (Has(field))
            {
                if (value is { } flag)
                {
                    set(flag);
                }
                else
                {
                    Fail(field, $"{field} is true or false.");
                }
            }
        }

        void Word<T>(string field, string? value, Func<string, T?> parse, string choices, Action<T> set)
            where T : struct
        {
            if (Has(field))
            {
                if (value is not null && parse(value.Trim().ToLowerInvariant()) is { } parsed)
                {
                    set(parsed);
                }
                else
                {
                    Fail(field, $"{field} is one of {choices}.");
                }
            }
        }

        void Level(string field, JsonElement? value, Action<int> set)
        {
            if (Has(field))
            {
                if (value is { } element && GateImport.GroupId(element, groups) is >= 0 and <= GroupLevels.Max and var id)
                {
                    set(id);
                }
                else
                {
                    Fail(field, $"{field} is a group's level (0 to {GroupLevels.Max}) or its name.");
                }
            }
        }

        Text("name", Name, int.MaxValue, value => tab.Name = value ?? string.Empty);
        Text("url", Url, 2000, value => tab.Url = value);
        Text("localUrl", LocalUrl, 2000, value => tab.LocalUrl = value);
        Text("image", Image, 1000, value => tab.Image = value);
        Text("pingUrl", PingUrl, 2000, value => tab.PingUrl = value);
        Text("sandbox", Sandbox, 1000, value => tab.IframeSandbox = value, preserveEmpty: true);
        Text("allow", Allow, 1000, value => tab.IframeAllow = value);
        Text("referrerPolicy", ReferrerPolicy, 40, value => tab.IframeReferrerPolicy = value);
        // Who may set it is the call's to say (AdminCall.MaySetOwnerRef).
        Text("ownerRef", OwnerRef, int.MaxValue, value => tab.OwnerRef = value);
        Flag("addToAdmin", AddToAdmin, value => tab.AddToAdmin = value);
        Flag("enabled", Enabled, value => tab.Enabled = value);
        Flag("default", Default, value => tab.IsDefault = value);
        Flag("ping", Ping, value => tab.Ping = value);
        Flag("preload", Preload, value => tab.Preload = value);
        Level("group", Group, value => tab.GroupId = value);
        Level("groupMax", GroupMax, value => tab.GroupIdMax = value);
        Word("opens", Opens, ParseOpens, "portal, new-window, this-window, homeport-page", value => (tab.Type, tab.SameWindow) = value);
        Word("timeout", Timeout, ParseTimeout, "none, close, reload", value => tab.Timeout = value);
        Word("frameSecurity", FrameSecurity, ParseFrameSecurity, "recommended, strict, compatible, custom", value => tab.IframeSecurity = value);

        if (Has("categoryId") && CategoryId is not >= 0)
        {
            Fail("categoryId", "categoryId is a category's categoryId, or 0 for none.");
        }
        else if (CategoryId is { } category)
        {
            tab.CategoryId = category;
        }

        if (Has("timeoutMs") && TimeoutMs is not >= 0)
        {
            Fail("timeoutMs", "timeoutMs is a number of milliseconds, 0 or more.");
        }
        else if (TimeoutMs is { } milliseconds)
        {
            tab.TimeoutMs = milliseconds;
        }

        return errors;
    }

    private static (TabType, bool)? ParseOpens(string value) => value switch
    {
        "portal" => (TabType.Iframe, false),
        "new-window" => (TabType.NewWindow, false),
        "this-window" => (TabType.NewWindow, true),
        "homeport-page" => (TabType.Internal, false),
        _ => null,
    };

    private static TabTimeout? ParseTimeout(string value) => value switch
    {
        "none" => TabTimeout.None,
        "close" => TabTimeout.Close,
        "reload" => TabTimeout.Reload,
        _ => null,
    };

    private static IframeSecurity? ParseFrameSecurity(string value) => value switch
    {
        "recommended" => IframeSecurity.Recommended,
        "strict" => IframeSecurity.Strict,
        "compatible" => IframeSecurity.Compatible,
        "custom" => IframeSecurity.Custom,
        _ => null,
    };
}
