// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Services;
using BitBook.App.Views;
using QRCoder;

namespace BitBook.App.Tests;

/// <summary>QR codes both ways (TODO 4.3b/c): what the app shows, it can read back, from a picture and from a camera frame.</summary>
public sealed class QrTests
{
    private const string Invite = "bitbook:invite?v=1&i=bb1qqqsyqcyq5rqwzqfpg9scrgwpugpzysnzs23v9ccrydpk8qarc0jqgp6w0d&c=abcdefghijklmnop";

    [Fact]
    public Task APictureOfTheShownCodeReadsBack()
    {
        return HeadlessUi.RunAsync(() =>
        {
            using QRCodeGenerator generator = new();
            using QRCodeData data = generator.CreateQrCode(Invite, QRCodeGenerator.ECCLevel.M);
            byte[] png = new PngByteQRCode(data).GetGraphic(8);
            Assert.Equal(Invite, QrDecoder.FromImage(png));
            Assert.NotNull(QrImageConverter.Instance.Convert(Invite, typeof(object), null, System.Globalization.CultureInfo.InvariantCulture));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ACameraFrameWithTheCodeReadsBack()
    {
        const int width = 640, height = 480, scale = 5;
        using QRCodeGenerator generator = new();
        using QRCodeData data = generator.CreateQrCode(Invite, QRCodeGenerator.ECCLevel.M);
        byte[] frame = new byte[width * height];
        Array.Fill(frame, (byte)200);
        int modules = data.ModuleMatrix.Count;
        int left = (width - (modules * scale)) / 2, top = (height - (modules * scale)) / 2;
        for (int y = 0; y < modules * scale; y++)
        {
            for (int x = 0; x < modules * scale; x++)
            {
                frame[((top + y) * width) + left + x] = data.ModuleMatrix[y / scale][x / scale] ? (byte)30 : (byte)220;
            }
        }

        Assert.Equal(Invite, QrDecoder.FromGray(frame, width, height));
    }

    [Fact]
    public Task AnythingElseReadsAsNoCode()
    {
        return HeadlessUi.RunAsync(() =>
        {
            Assert.Null(QrDecoder.FromImage(ReadOnlyMemory<byte>.Empty));
            Assert.Null(QrDecoder.FromImage("not a picture"u8.ToArray()));
            Assert.Null(QrDecoder.FromGray(new byte[640 * 480], 640, 480));
            Assert.Null(QrDecoder.FromGray(new byte[10], 640, 480));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void OnlyPicturesGoToTheDecoder()
    {
        Assert.True(PictureFormat.IsPicture([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0]));
        Assert.True(PictureFormat.IsPicture([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.True(PictureFormat.IsPicture("GIF89a"u8));
        Assert.True(PictureFormat.IsPicture("RIFF\0\0\0\0WEBP"u8));
        Assert.False(PictureFormat.IsPicture("RIFF\0\0\0\0AVI "u8));
        Assert.False(PictureFormat.IsPicture([0, 0, 0, 0x18, .. "ftypmp42"u8]));
        Assert.False(PictureFormat.IsPicture([]));
        Assert.False(PictureFormat.IsPictureFile(Path.Combine(AppContext.BaseDirectory, "no such file")));
    }

    [Fact]
    public Task AVideoAttachmentShowsNoPicture()
    {
        return HeadlessUi.RunAsync(() =>
        {
            string video = Path.Combine(AppContext.BaseDirectory, "clip.mp4");
            File.WriteAllBytes(video, [0, 0, 0, 0x18, .. "ftypmp42 and the rest"u8]);
            try
            {
                Assert.Null(LocalImageConverter.Instance.Convert(video, typeof(object), null, System.Globalization.CultureInfo.InvariantCulture));
            }
            finally
            {
                File.Delete(video);
            }

            return Task.CompletedTask;
        });
    }
}
