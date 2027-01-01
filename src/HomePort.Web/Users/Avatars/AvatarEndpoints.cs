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
    /// Sets the caller's picture, but only over the one just read, so a sync finishing meanwhile isn't silently undone;
    /// then deletes the old file if nobody uses it any more.
    /// </summary>
    private static async Task<IResult> ReplaceAsync(HttpContext http, HomePortDb db, AvatarFiles files, TimeProvider time, string? reference, string action, string result)
    {
        var cancellationToken = http.RequestAborted;
        var caller = CurrentUser.From(http);
        var current = caller.Id is { } id
            ? await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Id, u.Username, u.Image }).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (await SaveCheck.RefusalAsync(db, cancellationToken) is { } gone)
        {
            if (reference is not null)
            {
                files.Delete(reference);
            }

            return Results.Text(SaveCheck.PageMessage, statusCode: gone.Status);
        }

        var changed = current is null
            ? 0
            : await db.Users.Where(u => u.Id == current.Id && u.Image == current.Image).ExecuteUpdateAsync(u => u.SetProperty(x => x.Image, reference), cancellationToken);
        if (changed == 0)
        {
            if (reference is not null)
            {
                files.Delete(reference);
            }

            return Back("try-again");
        }

        await files.DeleteIfUnusedAsync(db, current!.Image, cancellationToken);
        db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, UserId = current.Id, Username = current.Username, Action = action });
        await db.SaveChangesAsync(cancellationToken);
        // The compat cookie carries the picture's URL, and the old file may be gone now.
        await CompatSession.ReissueAsync(http, current.Id, cancellationToken);
        return Back(result);
    }

    private static IResult Back(string result) => Results.Redirect($"{PagePath}?result={result}");
}
