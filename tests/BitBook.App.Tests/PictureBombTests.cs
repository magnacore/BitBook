// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using BitBook.App.Services;
using BitBook.App.Views;

namespace BitBook.App.Tests;

/// <summary>
/// Pictures made to fill the memory (THREAT_MODEL A7, TODO 5.43): a few kilobytes that decode to gigabytes. Their size is
/// read from the header, before a decoder sees them.
/// </summary>
public sealed class PictureBombTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "bombs", Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public Task AHugePictureIsNeverDecoded() => HeadlessUi.RunAsync(() =>
    {
        string bomb = Path.Combine(_root, "bomb.png");
        File.WriteAllBytes(bomb, Png(12_000, 12_000));
        long before = Peak();
        object? shown = LocalImageConverter.Instance.Convert(bomb, typeof(object), null, CultureInfo.InvariantCulture);
        long grew = Peak() - before;
        Assert.True(shown is null && grew < 100_000_000, $"{new FileInfo(bomb).Length} bytes took {grew / 1_000_000} MB; shown: {shown is not null}");
        return Task.CompletedTask;
    });

    [Fact]
    public Task OrdinaryPicturesOfEveryKindAreShown() => HeadlessUi.RunAsync(() =>
    {
        // Real files (tests/BitBook.App.Tests/pictures): what the header says must be understood for each.
        string folder = Path.Combine(AppContext.BaseDirectory, "pictures");
        string[] files = Directory.GetFiles(folder);
        Assert.True(files.Length >= 8, $"{files.Length} pictures");
        foreach (string file in files)
        {
            using FileStream stream = File.OpenRead(file);
            Assert.True(PictureFormat.CanDecode(stream), Path.GetFileName(file));
            Assert.NotNull(LocalImageConverter.Instance.Convert(file, typeof(object), null, CultureInfo.InvariantCulture));
        }

        return Task.CompletedTask;
    });

    [Fact]
    public void TheSizeIsReadFromEveryHeader()
    {
        static byte[] Header(ReadOnlySpan<byte> start, int at, ReadOnlySpan<byte> size)
        {
            byte[] header = new byte[64];
            start.CopyTo(header);
            size.CopyTo(header.AsSpan(at));
            return header;
        }

        byte[] bmpSize = [0x50, 0xC3, 0, 0, 0xB0, 0x3C, 0xFF, 0xFF]; // 50,000 × -50,000
        (string What, byte[] Bytes)[] bombs =
        [
            ("gif", Header("GIF89a"u8, 6, [0xFF, 0xFF, 0xFF, 0xFF])),
            ("bmp", Header("BM"u8, 18, bmpSize)),
            ("webp", Header("RIFF\0\0\0\0WEBPVP8X"u8, 24, [0xFF, 0xFF, 0, 0xFF, 0xFF, 0])),
            ("lossless webp", Header("RIFF\0\0\0\0WEBPVP8L"u8, 21, [0xFF, 0xFF, 0xFF, 0x0F])),
            ("old webp", Header("RIFF\0\0\0\0WEBPVP8 "u8, 26, [0xFF, 0x3F, 0xFF, 0x3F])),
            ("jpeg", Jpeg(0xC0, 65_000, 65_000)),
            ("progressive jpeg", Jpeg(0xC2, 12_000, 12_000)),
            ("jpeg without a frame", Jpeg(0xE1, 100, 100)),
            ("png cut short", Png(10, 10)[..20]),
        ];
        Assert.All(bombs, b => Assert.False(PictureFormat.CanDecode(new MemoryStream(b.Bytes)), b.What));

        // Two hundred megapixels from a phone, behind a large colour profile.
        Assert.True(PictureFormat.CanDecode(new MemoryStream(Jpeg(0xC0, 16_320, 12_240))));
        Assert.True(PictureFormat.CanDecode(new MemoryStream(Jpeg(0xC2, 6_000, 4_000))));
    }

    /// <summary>The start of a JPEG: two long segments, padding, then a frame header (or whatever <paramref name="marker"/> is).</summary>
    private static byte[] Jpeg(byte marker, int width, int height)
    {
        byte[] profile = [0xFF, 0xE2, 0xFF, 0xFF, .. new byte[65_533]];
        return [0xFF, 0xD8, .. profile, .. profile, 0xFF, 0xFF, marker, 0, 17, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, .. new byte[10]];
    }

    private static long Peak() => OperatingSystem.IsLinux()
        ? long.Parse(File.ReadLines("/proc/self/status").First(l => l.StartsWith("VmHWM", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024
        : 0;

    /// <summary>A white picture with one bit for each pixel.</summary>
    private static byte[] Png(int width, int height)
    {
        using MemoryStream file = new();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 1;
        Chunk("IHDR"u8, header);
        using (MemoryStream data = new())
        {
            using (ZLibStream zlib = new(data, CompressionLevel.Optimal, leaveOpen: true))
            {
                byte[] row = new byte[1 + ((width + 7) / 8)];
                row.AsSpan(1).Fill(0xFF);
                for (int y = 0; y < height; y++)
                {
                    zlib.Write(row);
                }
            }

            Chunk("IDAT"u8, data.ToArray());
        }

        Chunk("IEND"u8, []);
        return file.ToArray();

        void Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            byte[] number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            file.Write(number);
            file.Write(type);
            file.Write(data);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc(type, data));
            file.Write(number);
        }
    }

    private static uint Crc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in (byte[])[.. type, .. data])
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }
}
