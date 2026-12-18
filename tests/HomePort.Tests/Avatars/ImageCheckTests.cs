using HomePort.Web.Users.Avatars;

namespace HomePort.Tests.Avatars;

public sealed class ImageCheckTests
{
    // An IDAT chunk without data, its checksum included.
    private static readonly byte[] EmptyIdat = [0, 0, 0, 0, .. "IDAT"u8, 0x35, 0xAF, 0x06, 0x1E];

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

    [Fact]
    public void A_png_whose_data_chunks_are_all_empty_is_refused_but_an_extra_empty_one_is_fine()
    {
        // The signature and IHDR, then the IDAT and IEND chunks.
        var header = TestImages.Png[..33];
        var iend = TestImages.Png[^12..];

        Assert.Null(AvatarFiles.Sniff([.. header, .. EmptyIdat, .. iend]));
        Assert.Equal(".png", AvatarFiles.Sniff([.. header, .. EmptyIdat, .. TestImages.Png[33..]]));
    }

    [Fact]
    public void A_jpeg_scan_without_data_is_refused()
    {
        var jpeg = TestImages.Jpeg;
        var sos = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA]);
        var scanStart = sos + 2 + ((jpeg[sos + 2] << 8) | jpeg[sos + 3]);

        Assert.Null(AvatarFiles.Sniff([.. jpeg[..scanStart], 0xFF, 0xD9]));
        // A restart marker and fill bytes aren't data either.
        Assert.Null(AvatarFiles.Sniff([.. jpeg[..scanStart], 0xFF, 0xD0, 0xFF, 0xFF, 0xD9]));
        // An escaped 0xFF is.
        Assert.Equal(".jpg", AvatarFiles.Sniff([.. jpeg[..scanStart], 0xFF, 0x00, 0xFF, 0xD9]));
    }

    [Fact]
    public void A_gif_image_without_data_is_refused()
    {
        // Header, color table, image descriptor and the LZW code size; then straight to the block terminator and trailer.
        Assert.Null(AvatarFiles.Sniff([.. TestImages.Gif[..30], 0x00, 0x3B]));
    }

    [Fact]
    public void A_webp_with_an_empty_vp8_partition_or_only_a_vp8l_header_is_refused()
    {
        var emptyPartition = TestImages.WebpLossy.ToArray();
        // The frame tag's 19-bit first partition size (bits 5 to 23 of the VP8 chunk's first three bytes).
        emptyPartition[20] &= 0x1F;
        emptyPartition[21] = 0;
        emptyPartition[22] = 0;

        // A VP8L chunk with just its five-byte header (and the padding byte to an even size).
        byte[] headerOnly = [.. "RIFF"u8, 18, 0, 0, 0, .. "WEBP"u8, .. "VP8L"u8, 5, 0, 0, 0, .. TestImages.WebpLossless[20..25], 0];

        Assert.Null(AvatarFiles.Sniff(emptyPartition));
        Assert.Null(AvatarFiles.Sniff(headerOnly));
    }
}
