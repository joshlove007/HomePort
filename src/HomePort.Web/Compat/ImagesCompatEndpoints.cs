using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Plugins;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's tab image and icon routes (docs/spec/api/index.md, "image", "icon"), level 1, for icon pickers. HomePort's
/// "built-in" images are the dashboard-icons logos (<c>dashboard-icons::&lt;name&gt;</c>, served from their CDN);
/// uploads are <see cref="IconFiles"/> in <c>&lt;DataPath&gt;/images/tabs</c> (<c>images/tabs/&lt;file&gt;</c>, random
/// names, PNG/JPEG/GIF/WebP/ICO of at most 1 MB, checked to be well formed; SVG is refused). Rows carry the reference to
/// store in a tab's <c>image</c> and the URL to show; never a path on disk.
/// </summary>
internal static class ImagesCompatEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    public static void MapImagesCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/image", (HomePortOptions options) => OrganizrResponse.Success(AllImages(options))).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapGet("/image/select", Select).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPost("/image", UploadAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapDelete("/image/{image}", DeleteAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
        api.MapGet("/icon", Icons).RequireCompatGroup(GroupLevels.CoAdmin);
    }

    /// <summary><c>?search=</c> (part of the name), <c>?page=</c> (from 1) and <c>?limit=</c> (1 to <see cref="MaxPageSize"/>).</summary>
    private static IResult Select(HomePortOptions options, string? search, string? page, string? limit)
    {
        var size = Math.Clamp(int.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : DefaultPageSize, 1, MaxPageSize);
        var number = Math.Max(int.TryParse(page, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 1, 1);
        var term = search?.Trim() ?? string.Empty;
        var matches = AllImages(options).Where(row => ((string)row["name"]!).Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        var items = matches.Skip((int)Math.Min((long)(number - 1) * size, int.MaxValue)).Take(size).ToList();
        return OrganizrResponse.Success(new Dictionary<string, object>
        {
            ["results"] = items,
            ["page"] = number,
            ["limit"] = size,
            ["total"] = matches.Count,
            ["more"] = (long)number * size < matches.Count,
        });
    }

    private static async Task<IResult> UploadAsync(HttpContext http, HomePortOptions options, HomePortDb db, TimeProvider time)
    {
        if (!http.Request.HasFormContentType)
        {
            return AdminError.NotSupplied("file").ToCompatResult();
        }

        if (http.Request.ContentLength > IconFiles.MaxBytes + (64 * 1024))
        {
            return OrganizrResponse.Error("Upload an image of at most 1 MB", StatusCodes.Status413PayloadTooLarge);
        }
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if ((form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null)) is not { Length: > 0 } file)
        {
            return AdminError.NotSupplied("file").ToCompatResult();
        }

        if (file.Length > IconFiles.MaxBytes)
        {
            return OrganizrResponse.Error("Upload an image of at most 1 MB", StatusCodes.Status413PayloadTooLarge);
        }

        using var buffer = new MemoryStream();
        await using (var stream = file.OpenReadStream())
        {
            await stream.CopyToAsync(buffer, http.RequestAborted);
        }

        var bytes = buffer.ToArray();
        if (IconFiles.Sniff(bytes) is not { } extension || !ImageCheck.IsWellFormed(bytes, extension))
        {
            return OrganizrResponse.Error("Upload a PNG, JPEG, GIF, WebP or ICO image", StatusCodes.Status422UnprocessableEntity);
        }

        using var saved = new MemoryStream(bytes);
        var reference = (await IconFiles.SaveAsync(options, saved, http.RequestAborted))!;
        var name = reference[IconFiles.UploadReferencePrefix.Length..];
        AdminAudit.Add(db, CompatCaller.From(http), time, "tab.image.upload", $"Image {name}");
        await db.SaveChangesAsync(http.RequestAborted);
        return OrganizrResponse.Success(Upload(name), "Image uploaded");
    }

    private static async Task<IResult> DeleteAsync(string image, HttpContext http, HomePortOptions options, HomePortDb db, TimeProvider time)
    {
        var folder = Path.GetFullPath(IconFiles.Folder(options));
        var path = TabIcons.IsUploadFileName(image) ? Path.GetFullPath(Path.Combine(folder, image)) : null;
        if (path is null || !path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path))
        {
            return OrganizrResponse.Error("Image not found", StatusCodes.Status404NotFound);
        }

        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        File.Delete(path);
        AdminAudit.Add(db, CompatCaller.From(http), time, "tab.image.delete", $"Image {image}");
        await db.SaveChangesAsync(http.RequestAborted);
        return OrganizrResponse.Success(null, "Image deleted", StatusCodes.Status204NoContent);
    }

    /// <summary>
    /// The bundled icon fonts' icons as <c>&lt;set&gt;::&lt;name&gt;</c> references, by set. <c>?search=</c> narrows to
    /// names containing it (best first, at most 500), <c>?set=</c> to one set.
    /// </summary>
    private static IResult Icons(string? search, string? set)
    {
        var sets = IconFonts.Sets.Where(s => string.IsNullOrEmpty(set) || string.Equals(s.Name, set, StringComparison.OrdinalIgnoreCase));
        var term = search?.Trim();
        return OrganizrResponse.Success(sets.Select(s => new Dictionary<string, object>
        {
            ["set"] = s.Name,
            ["label"] = s.Label,
            ["icons"] = string.IsNullOrEmpty(term)
                ? IconCatalogue.Value[s.Name]
                : IconFonts.Search(term, s.Name, 500).Select(match => match.Reference).ToList(),
        }).ToList());
    }

    private static readonly Lazy<Dictionary<string, List<string>>> IconCatalogue = new(() =>
        IconFonts.Sets.ToDictionary(
            s => s.Name,
            s => IconFonts.Search(null, s.Name, int.MaxValue).Select(match => match.Reference).Order(StringComparer.Ordinal).ToList(),
            StringComparer.Ordinal));

    /// <summary>Uploads (newest first), then the dashboard-icons logos by name.</summary>
    private static List<Dictionary<string, object?>> AllImages(HomePortOptions options)
    {
        var folder = new DirectoryInfo(IconFiles.Folder(options));
        var uploads = folder.Exists
            ? folder.EnumerateFiles().Where(f => TabIcons.IsUploadFileName(f.Name))
                .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => Upload(f.Name))
            : [];
        return [.. uploads, .. AllLogos.Value];
    }

    private static readonly Lazy<List<Dictionary<string, object?>>> AllLogos = new(() =>
        [.. DashboardIcons.All.Select(name => new Dictionary<string, object?>
        {
            ["name"] = name,
            ["type"] = "dashboard-icons",
            ["image"] = IconFiles.DashboardIconsPrefix + name,
            ["url"] = TabIcons.DashboardIconsBase + name + ".svg",
        })]);

    private static Dictionary<string, object?> Upload(string file) => new()
    {
        ["name"] = file,
        ["type"] = "upload",
        ["image"] = IconFiles.UploadReferencePrefix + file,
        ["url"] = TabIcons.UploadPath + file,
    };
}
