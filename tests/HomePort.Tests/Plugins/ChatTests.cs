using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Plugins.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plugins;

/// <summary>The Chat plugin: who may chat, text only, limits, deleting, the event stream and the Organizr routes.</summary>
public sealed class ChatTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public ChatTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Chat_needs_the_plugin_a_signed_in_caller_in_its_group_and_the_page_header()
    {
        await UseAsync(new ChatSettings());
        using var user = await SignInAsync(GroupLevels.User);
        var off = await SendAsync(user, HttpMethod.Get, "messages");

        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.PowerUser });
        using var powerUser = await SignInAsync(GroupLevels.PowerUser);
        using var guest = _factory.AnonymousClient();
        var tooLow = await SendAsync(user, HttpMethod.Get, "messages");
        var anonymous = await SendAsync(guest, HttpMethod.Get, "messages");
        using var noHeader = await powerUser.GetAsync(new Uri($"{ChatEndpoints.BasePath}/messages", UriKind.Relative), Cancel);
        var allowed = await SendAsync(powerUser, HttpMethod.Get, "messages");
        var portal = await powerUser.GetStringAsync(new Uri("/plugins/chat", UriKind.Relative), Cancel);
        var userPortal = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, tooLow.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains($"href=\"{ChatPage.Path}\"", portal, StringComparison.Ordinal);
        Assert.Contains("<h1 id=\"hp-chat-title\">Chat</h1>", portal, StringComparison.Ordinal);
        // The page keeps only as many messages as the history shows (chat.js trims to it).
        Assert.Contains("data-limit=\"200\"", portal, StringComparison.Ordinal);
        Assert.DoesNotContain($"href=\"{ChatPage.Path}\"", userPortal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Messages_are_plain_text_and_never_markup()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var user = await SignInAsync(GroupLevels.User);
        const string Attack = "<script>alert('x')</script><img src=x onerror=alert(1)> \u202Eevil\u0007";

        using var posted = await SendAsync(user, HttpMethod.Post, "messages", new { text = Attack });
        var message = JsonElement.Parse(await posted.Content.ReadAsStringAsync(Cancel));
        var page = await user.GetStringAsync(new Uri("/plugins/chat", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Equal("<script>alert('x')</script><img src=x onerror=alert(1)> evil", message.GetProperty("text").GetString());
        Assert.Contains("&lt;script&gt;alert(", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x", page, StringComparison.Ordinal);
        Assert.Equal("application/json", posted.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("\u0007\u202E")]
    public async Task Empty_too_long_or_too_tall_messages_are_refused(string text)
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var user = await SignInAsync(GroupLevels.User);

        foreach (var body in new[] { text, new string('x', ChatRules.MaxLength + 1), string.Join('\n', Enumerable.Repeat("line", ChatRules.MaxLines + 1)) })
        {
            using var response = await SendAsync(user, HttpMethod.Post, "messages", new { text = body });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }
    }

    [Fact]
    public async Task Posting_is_limited_per_person_and_only_from_homeports_pages()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var user = await SignInAsync(GroupLevels.User);
        using var other = await SignInAsync(GroupLevels.User);

        for (var i = 0; i < ChatRules.MessagesPerMinute; i++)
        {
            using var ok = await SendAsync(user, HttpMethod.Post, "messages", new { text = $"message {i}" });
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await SendAsync(user, HttpMethod.Post, "messages", new { text = "one too many" });
        using var stillFine = await SendAsync(other, HttpMethod.Post, "messages", new { text = "someone else" });
        using var crossSite = await SendAsync(other, HttpMethod.Post, "messages", new { text = "from elsewhere" }, crossSite: true);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stillFine.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
    }

    [Fact]
    public async Task Only_co_admins_delete_and_deleting_is_audited_without_the_text()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var user = await SignInAsync(GroupLevels.User);
        using var coAdmin = await SignInAsync(GroupLevels.CoAdmin);
        using var posted = await SendAsync(user, HttpMethod.Post, "messages", new { text = "a private remark" });
        var id = JsonElement.Parse(await posted.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt64();

        using var denied = await SendAsync(user, HttpMethod.Delete, $"messages/{id}");
        using var deleted = await SendAsync(coAdmin, HttpMethod.Delete, $"messages/{id}");

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(await _factory.QueryAsync(db => db.ChatMessages.AnyAsync(m => m.Id == id, Cancel)));
        var audit = Assert.Single(await _factory.AuditAsync("chat.delete"), a => a.Detail!.Contains($"message {id} ", StringComparison.Ordinal));
        Assert.DoesNotContain("private remark", audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_page_deletes_a_message_within_its_own_change()
    {
        var coAdmin = await _factory.AddUserAsync(CompatCalls.Unique("chat"), GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(coAdmin);
        var message = new ChatMessage { Time = DateTime.UtcNow, UserId = coAdmin.Id, Username = coAdmin.Username, Text = "a private remark" };
        await _factory.UpdateAsync(db =>
        {
            db.ChatMessages.Add(message);
            return db.SaveChangesAsync(Cancel);
        });
        var session = await _factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == coAdmin.Id).Select(s => s.Id).SingleAsync(Cancel));
        var caller = new CurrentUser(coAdmin.Id, coAdmin.Username, coAdmin.GroupId, session);

        // What ChatAdminPage does through ChangeInScopeAsync.
        Task<HomePort.Web.Admin.AdminError?> DeleteAsync() => AdminPage.RunAsCallerAsync(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System,
            (services, current) => ChatRules.DeleteAsync(services, current, message.Id, Cancel));

        Assert.Null(await DeleteAsync());
        Assert.False(await _factory.QueryAsync(db => db.ChatMessages.AnyAsync(m => m.Id == message.Id, Cancel)));
        Assert.Single(await _factory.AuditAsync("chat.delete"), a => a.Detail!.Contains($"message {message.Id} ", StringComparison.Ordinal));
        Assert.Equal(404, (await DeleteAsync())?.Status);
    }

    [Fact]
    public async Task The_stream_delivers_new_messages_as_they_are_sent()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var listener = await SignInAsync(GroupLevels.User);
        using var sender = await SignInAsync(GroupLevels.User);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        using var stream = await listener.GetAsync(new Uri($"{ChatEndpoints.BasePath}/stream", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));
        await ReadUntilAsync(reader, "event: ready", timeout.Token);
        using var posted = await SendAsync(sender, HttpMethod.Post, "messages", new { text = "hello <listener>" });
        var data = await ReadUntilAsync(reader, "data: {", timeout.Token);

        Assert.Equal("hello <listener>", JsonElement.Parse(data["data: ".Length..]).GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_busy_stream_still_ends_soon_after_its_session_is_revoked()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var listener = await SignInAsync(GroupLevels.User);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var interval = ChatEndpoints.RecheckInterval;
        ChatEndpoints.RecheckInterval = TimeSpan.FromSeconds(1);
        try
        {
            using var stream = await listener.GetAsync(new Uri($"{ChatEndpoints.BasePath}/stream", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));
            await ReadUntilAsync(reader, "event: ready", timeout.Token);
            using (var signOut = await listener.GetAsync(new Uri("/test/signout", UriKind.Relative), timeout.Token))
            {
                signOut.EnsureSuccessStatusCode();
            }

            // Messages more often than the check interval: the stream must still check, and end.
            using var busy = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var chatter = Task.Run(async () =>
            {
                var senders = new List<HttpClient>();
                try
                {
                    for (var i = 0; !busy.IsCancellationRequested; i++)
                    {
                        if (i % ChatRules.MessagesPerMinute == 0)
                        {
                            senders.Add(await SignInAsync(GroupLevels.User));
                        }

                        using var posted = await SendAsync(senders[^1], HttpMethod.Post, "messages", new { text = $"busy {i}" });
                        await Task.Delay(150, busy.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    senders.ForEach(sender => sender.Dispose());
                }
            }, timeout.Token);

            await ReadUntilAsync(reader, "event: end", timeout.Token);
            await busy.CancelAsync();
            await chatter;
        }
        finally
        {
            ChatEndpoints.RecheckInterval = interval;
        }
    }

    [Fact]
    public async Task A_clear_tells_pages_the_newest_message_it_covered()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.User });
        using var sender = await SignInAsync(GroupLevels.User);
        using var posted = await SendAsync(sender, HttpMethod.Post, "messages", new { text = "before the clear" });
        var id = JsonElement.Parse(await posted.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt64();
        // What every open stream reads from. The event is there as soon as the clear is done, so there's nothing to wait for.
        using var page = _factory.Services.GetRequiredService<ChatHub>().Listen(int.MaxValue)!;

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await ChatRules.ClearAsync(scope.ServiceProvider, new HomePort.Web.Auth.CurrentUser(null, "clear-test", GroupLevels.Admin, null), Cancel);
        }

        Assert.True(page.Reader.TryRead(out var told));
        Assert.Equal("clear", told.Type);
        // As chat.js reads it.
        Assert.True(JsonSerializer.SerializeToElement(told.Data, JsonSerializerOptions.Web).GetProperty("upTo").GetInt64() >= id);
        Assert.False(await _factory.QueryAsync(db => db.ChatMessages.AnyAsync(m => m.Id <= id, Cancel)));
    }

    [Fact]
    public void A_listener_too_far_behind_is_cut_off_instead_of_losing_events()
    {
        var hub = new ChatHub();
        using var slow = hub.Listen(1)!;
        using var reading = hub.Listen(2)!;

        for (var i = 0; i < ChatHub.Pending; i++)
        {
            hub.Publish(new ChatEvent("message", i));
            Assert.True(reading.Reader.TryRead(out _));
        }

        Assert.False(slow.Lost);
        hub.Publish(new ChatEvent("delete", new { id = 1 }));

        Assert.True(slow.Lost);
        Assert.False(reading.Lost);
        Assert.True(reading.Reader.TryRead(out var delete));
        Assert.Equal("delete", delete.Type);
    }

    [Fact]
    public async Task Organizr_routes_follow_the_chat_group()
    {
        await UseAsync(new ChatSettings { Enabled = true, GroupId = GroupLevels.PowerUser });
        using var powerUser = await SignInAsync(GroupLevels.PowerUser);
        using var user = await SignInAsync(GroupLevels.User);

        var posted = await CompatCalls.PostAsync(powerUser, "/api/v2/plugins/chat/message", new { message = "from a script" });
        var list = await CompatCalls.GetAsync(powerUser, "/api/v2/plugins/chat/message");
        var denied = await CompatCalls.GetAsync(user, "/api/v2/plugins/chat/message");
        var form = await CompatCalls.GetAsync(powerUser, "/api/v2/plugins/chat/settings");

        posted.AssertSuccess("Message sent");
        Assert.Equal("from a script", posted.Data.GetProperty("message").GetString());
        var row = list.Data.EnumerateArray().Last();
        Assert.Equal(posted.Data.GetProperty("id").GetInt64(), row.GetProperty("id").GetInt64());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("ip").ValueKind);
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$", row.GetProperty("date").GetString());
        denied.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        form.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Messages_past_the_retention_are_deleted()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.ChatMessages.AddRange(
                new ChatMessage { Time = DateTime.UtcNow.AddDays(-40), Username = "old", Text = "old news" },
                new ChatMessage { Time = DateTime.UtcNow.AddDays(-1), Username = "new", Text = "fresh" });
            await db.SaveChangesAsync(Cancel);
        });

        var kept = await _factory.QueryAsync(db => ChatRules.PruneAsync(db, TimeProvider.System, new ChatSettings(), DateTime.UtcNow, Cancel));
        var pruned = await _factory.QueryAsync(db => ChatRules.PruneAsync(db, TimeProvider.System, new ChatSettings { RetentionDays = 30 }, DateTime.UtcNow, Cancel));

        Assert.Equal(0, kept);
        Assert.True(pruned >= 1);
        Assert.False(await _factory.QueryAsync(db => db.ChatMessages.AnyAsync(m => m.Text == "old news", Cancel)));
        Assert.True(await _factory.QueryAsync(db => db.ChatMessages.AnyAsync(m => m.Text == "fresh", Cancel)));
    }

    private Task UseAsync(ChatSettings settings) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(ChatSettings.Section, settings, Cancel));

    private async Task<HttpClient> SignInAsync(int group) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique($"chat{group}"), group));

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, bool crossSite = false)
    {
        using var request = new HttpRequestMessage(method, new Uri($"{ChatEndpoints.BasePath}/{path}", UriKind.Relative))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Add(ChatAccess.ClientHeader, "1");
        if (crossSite)
        {
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
        }

        return await client.SendAsync(request, Cancel);
    }

    /// <summary>The first line starting with <paramref name="start"/>.</summary>
    private static async Task<string> ReadUntilAsync(StreamReader reader, string start, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } read)
        {
            if (read.StartsWith(start, StringComparison.Ordinal))
            {
                return read;
            }
        }

        throw new Xunit.Sdk.XunitException($"The stream ended before '{start}'.");
    }
}
