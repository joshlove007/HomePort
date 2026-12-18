using HomePort.Web.Import;

namespace HomePort.Tests;

public sealed class ImportUploadsTests
{
    [Fact]
    public async Task Uploads_go_to_a_fresh_private_folder_created_on_first_use_and_deleted_afterwards()
    {
        using var data = new TempDirectory();
        var uploads = new ImportUploads(data.Path);

        await uploads.SaveDatabaseAsync(new MemoryStream([1, 2, 3]), TestContext.Current.CancellationToken);
        await uploads.SaveConfigAsync(new MemoryStream([4]), TestContext.Current.CancellationToken);
        Assert.Null(await uploads.SaveImageAsync(ImportImageKind.TabImage, "myapp.png", new MemoryStream([5]), TestContext.Current.CancellationToken));
        Assert.NotNull(await uploads.SaveImageAsync(ImportImageKind.TabImage, "../escape.png", new MemoryStream([6]), TestContext.Current.CancellationToken));

        var folder = uploads.Folder;
        Assert.StartsWith(Path.Combine(data.Path, "import", "upload-"), folder, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(uploads.DatabasePath, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(uploads.ConfigPath));
        Assert.Equal(Path.Combine(folder, "images", "userTabs", "myapp.png"), Assert.Single(uploads.Images));
        Assert.False(File.Exists(Path.Combine(folder, "escape.png")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        }

        uploads.Dispose();

        Assert.False(Directory.Exists(folder));
        Assert.Empty(uploads.Images);
    }

    [Fact]
    public async Task Tab_images_and_avatars_of_the_same_name_stay_apart_and_nothing_is_overwritten()
    {
        using var data = new TempDirectory();
        using var uploads = new ImportUploads(data.Path);
        var cancel = TestContext.Current.CancellationToken;

        Assert.Null(await uploads.SaveImageAsync(ImportImageKind.TabImage, "same.png", new MemoryStream([1]), cancel));
        Assert.Null(await uploads.SaveImageAsync(ImportImageKind.Avatar, "same.png", new MemoryStream([2]), cancel));
        Assert.Contains("already uploaded", await uploads.SaveImageAsync(ImportImageKind.TabImage, "same.png", new MemoryStream([3]), cancel), StringComparison.Ordinal);

        Assert.Equal(2, uploads.Images.Count);
        Assert.Equal([1], await File.ReadAllBytesAsync(Path.Combine(uploads.Folder, "images", "userTabs", "same.png"), cancel));
        Assert.Equal([2], await File.ReadAllBytesAsync(Path.Combine(uploads.Folder, "images", "userAvatars", "same.png"), cancel));

        // The importer picks the upload from the folder matching the reference.
        var report = new HomePort.Import.ImportReport();
        var images = new HomePort.Import.ImageMapper(data.Path, webRoot: null, uploads.Images, report);
        Assert.Equal("images/tabs/same.png", images.Map("data/userTabs/same.png", "tab 'T'"));
        Assert.Equal("images/avatars/same.png", images.Map("plugins/images/userAvatars/same.png", "user 'U'"));
        var staging = Directory.CreateDirectory(Path.Combine(data.Path, "staging")).FullName;
        images.Stage(staging);
        images.MoveStagedIntoPlace();
        Assert.Equal([1], await File.ReadAllBytesAsync(Path.Combine(data.Path, "images", "tabs", "same.png"), cancel));
        Assert.Equal([2], await File.ReadAllBytesAsync(Path.Combine(data.Path, "images", "avatars", "same.png"), cancel));
    }

    [Fact]
    public void Abandoned_uploads_are_removed_after_an_hour()
    {
        using var data = new TempDirectory();
        var old = Directory.CreateDirectory(Path.Combine(data.Path, "import", "upload-old"));
        var recent = Directory.CreateDirectory(Path.Combine(data.Path, "import", "upload-recent"));
        Directory.SetLastWriteTimeUtc(old.FullName, DateTime.UtcNow.AddHours(-2));

        ImportUploads.DeleteAbandoned(data.Path, DateTime.UtcNow);

        Assert.False(Directory.Exists(old.FullName));
        Assert.True(Directory.Exists(recent.FullName));
    }

    [Fact]
    public async Task An_open_page_s_uploads_are_never_cleaned_up_however_old()
    {
        using var data = new TempDirectory();
        using var uploads = new ImportUploads(data.Path);
        await uploads.SaveConfigAsync(new MemoryStream([1]), TestContext.Current.CancellationToken);
        Directory.SetLastWriteTimeUtc(uploads.Folder, DateTime.UtcNow.AddHours(-5));

        ImportUploads.DeleteAbandoned(data.Path, DateTime.UtcNow);

        Assert.True(File.Exists(uploads.ConfigPath));
    }
}
