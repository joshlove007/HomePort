using HomePort.Web.Users.Avatars;

namespace HomePort.Tests.Avatars;

public sealed class ImageCheckTests
{
    public static TheoryData<string, string> Images => new()
    {
        { nameof(TestImages.Png), ".png" },
        { nameof(TestImages.Jpeg), ".jpg" },
        { nameof(TestImages.ProgressiveJpeg), ".jpg" },
        { nameof(TestImages.Gif), ".gif" },
        { nameof(TestImages.WebpLossy), ".webp" },
        { nameof(TestImages.WebpLossless), ".webp" },
        { nameof(TestImages.WebpExtended), ".webp" },
        { nameof(TestImages.WebpAnimated), ".webp" },
    };

    [Theory]
    [MemberData(nameof(Images))]
    public void Complete_images_are_accepted_and_every_cut_off_copy_refused(string name, string extension)
    {
        var image = (byte[])typeof(TestImages).GetField(name)!.GetValue(null)!;

        Assert.Equal(extension, AvatarFiles.Sniff(image));
        for (var length = 0; length < image.Length; length++)
        {
            Assert.Null(AvatarFiles.Sniff(image.AsSpan(0, length)));
        }
    }

    [Fact]
    public void A_jpeg_may_have_data_after_its_end_marker()
    {
        Assert.Equal(".jpg", AvatarFiles.Sniff([.. TestImages.Jpeg, .. "trailer"u8]));
    }

    [Fact]
    public void A_png_with_a_damaged_chunk_is_refused()
    {
        var damaged = TestImages.Png.ToArray();
        // A byte inside the IDAT chunk's data: its checksum no longer matches.
        damaged[45] ^= 0x40;

        Assert.Null(AvatarFiles.Sniff(damaged));
    }

    [Fact]
    public void Headers_without_a_real_image_are_refused()
    {
        byte[] jpegWithoutFrame = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xD9];
        byte[] gifWithoutImage = [.. "GIF89a"u8, 2, 0, 2, 0, 0, 0, 0, 0x3B];
        var zeroWidthWebp = TestImages.WebpLossy.ToArray();
        // The VP8 frame's 14-bit width.
        zeroWidthWebp[26] = 0;
        zeroWidthWebp[27] = 0;

        Assert.Null(AvatarFiles.Sniff(jpegWithoutFrame));
        Assert.Null(AvatarFiles.Sniff(gifWithoutImage));
        Assert.Null(AvatarFiles.Sniff(zeroWidthWebp));
        Assert.Null(AvatarFiles.Sniff([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4]));
    }
}
