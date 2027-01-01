using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// The account page's forms (<c>Components/Portal/AccountPicture.razor</c>): upload or remove your own picture. Both
/// need a valid antiforgery token and answer with a redirect back to the page, which shows the result.
/// </summary>
internal static class AvatarEndpoints
{
    public const string PagePath = "/account/picture";
    public const string UploadPath = "/account/picture/upload";
    public const string RemovePath = "/account/picture/remove";

    // The picture plus the form's other fields and multipart overhead.
    private const long MaxRequestBytes = AvatarFiles.MaxBytes + (64 * 1024);

    public static void MapAvatarEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(UploadPath, UploadAsync).RequireGroup(GroupLevels.AnySignedIn);
        app.MapPost(RemovePath, RemoveAsync).RequireGroup(GroupLevels.AnySignedIn);
    }

    private static async Task<IResult> UploadAsync(HttpContext http, IAntiforgery antiforgery, HomePortDb db, AvatarFiles files, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxRequestBytes;
        }

        if (http.Request.ContentLength > MaxRequestBytes)
        {
            return Back("too-big");
        }

        if (!http.Request.HasFormContentType)
        {
            return Results.BadRequest();
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = MaxRequestBytes, ValueCountLimit = 16 }, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or (BadHttpRequestException and not AdminApi.RequestBody.RefusedException))
        {
            return Back("too-big");
        }

        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        if (form.Files.GetFile("picture") is not { Length: > 0 } file)
        {
            return Back("missing");
        }

        if (file.Length > AvatarFiles.MaxBytes)
        {
            return Back("too-big");
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        if (bytes.Length > AvatarFiles.MaxBytes || AvatarFiles.Sniff(bytes) is null)
        {
            return Back(bytes.Length > AvatarFiles.MaxBytes ? "too-big" : "not-image");
        }

        if (await files.SaveAsync(bytes, upload: true, cancellationToken) is not { } reference)
        {
            return Back("not-image");
        }

        return await ReplaceAsync(http, db, files, time, reference, "user.avatar.upload", "saved");
    }

    private static async Task<IResult> RemoveAsync(HttpContext http, IAntiforgery antiforgery, HomePortDb db, AvatarFiles files, TimeProvider time)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        return await ReplaceAsync(http, db, files, time, null, "user.avatar.remove", "removed");
    }

    /// <summary>
    /// Sets the caller's picture, then deletes the old file if nobody uses it any more. The old one is read in the same
    /// transaction, so a sync finishing meanwhile can't leave its file behind.
    /// </summary>
    private static async Task<IResult> ReplaceAsync(HttpContext http, HomePortDb db, AvatarFiles files, TimeProvider time, string? reference, string action, string result)
    {
        var cancellationToken = http.RequestAborted;
        var caller = CurrentUser.From(http);
        string? previous = null;
        var changed = false;
        var gone = await AdminWrite.RunAsync(db, async () =>
        {
            if (caller.Id is not { } id ||
                await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Username, u.Image }).FirstOrDefaultAsync(cancellationToken) is not { } current)
            {
                return null;
            }

            previous = current.Image;
            changed = await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Image, reference), cancellationToken) > 0;
            db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, UserId = id, Username = current.Username, Action = action });
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (!changed)
        {
            if (reference is not null)
            {
                files.Delete(reference);
            }

            return gone is not null ? Results.Text(SaveCheck.PageMessage, statusCode: gone.Status) : Back("try-again");
        }

        await files.DeleteIfUnusedAsync(db, previous, cancellationToken);
        // The compat cookie carries the picture's URL, and the old file may be gone now.
        await CompatSession.ReissueAsync(http, caller.Id!.Value, cancellationToken);
        return Back(result);
    }

    private static IResult Back(string result) => Results.Redirect($"{PagePath}?result={result}");
}
