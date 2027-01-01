// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ZXing;
using ZXing.Common;

namespace BitBook.App.Services;

/// <summary>
/// Reads QR codes (TODO 4.3b): from a picture the user opens, and from camera frames a head grabs. Managed code only
/// (ZXing.Net, Apache-2.0), so every head shares it. Only QR codes are looked for, and nothing leaves the process.
/// </summary>
public static class QrDecoder
{
    private static readonly DecodingOptions Options = new()
    {
        PossibleFormats = [BarcodeFormat.QR_CODE],
        TryHarder = true,
    };

    /// <summary>The QR code in an 8-bit greyscale frame (one byte per pixel, rows packed), or <see langword="null"/>.</summary>
    public static string? FromGray(byte[] pixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0 || pixels.Length < width * height)
        {
            return null;
        }

        RGBLuminanceSource source = new(pixels, width, height, RGBLuminanceSource.BitmapFormat.Gray8);
        return Decode(source);
    }

    /// <summary>The QR code in a picture (PNG, JPEG, BMP…), or <see langword="null"/> if it isn't one or holds none.</summary>
    public static string? FromImage(ReadOnlyMemory<byte> image)
    {
        using MemoryStream stream = new(image.ToArray(), writable: false);
        if (!PictureFormat.CanDecode(stream))
        {
            return null;
        }

        try
        {
            stream.Position = 0;
            using Bitmap bitmap = Bitmap.DecodeToWidth(stream, 1600);
            PixelSize size = bitmap.PixelSize;
            RGBLuminanceSource.BitmapFormat format = bitmap.Format == PixelFormat.Rgba8888 ? RGBLuminanceSource.BitmapFormat.RGBA32
                : bitmap.Format == PixelFormat.Bgra8888 ? RGBLuminanceSource.BitmapFormat.BGRA32
                : RGBLuminanceSource.BitmapFormat.Unknown;
            if (format == RGBLuminanceSource.BitmapFormat.Unknown)
            {
                return null;
            }

            int stride = size.Width * 4;
            byte[] pixels = new byte[stride * size.Height];
            nint buffer = Marshal.AllocHGlobal(pixels.Length);
            try
            {
                bitmap.CopyPixels(new PixelRect(size), buffer, pixels.Length, stride);
                Marshal.Copy(buffer, pixels, 0, pixels.Length);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return Decode(new RGBLuminanceSource(pixels, size.Width, size.Height, format));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or IOException or ExternalException)
        {
            return null;
        }
    }

    private static string? Decode(LuminanceSource source)
    {
        BarcodeReaderGeneric reader = new() { Options = Options, AutoRotate = true };
        return reader.Decode(source)?.Text;
    }
}
