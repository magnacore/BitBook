// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using BitBook.App.Services;
using BitBook.App.ViewModels;
using QRCoder;

namespace BitBook.App.Views;

/// <summary>Turns an invite or pairing link into its QR code image (the QR panel, DESIGN.md §6).</summary>
public sealed class QrImageConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static QrImageConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string { Length: > 0 } text)
        {
            return null;
        }

        using QRCodeGenerator generator = new();
        using QRCodeData data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using PngByteQRCode png = new(data);
        using MemoryStream stream = new(png.GetGraphic(8));
        return new Bitmap(stream);
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>An RFC 3339 time as "5m ago", or "never" (<see cref="Display.Since"/>).</summary>
public sealed class SinceConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static SinceConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return Display.Since(value as string, DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>Loads a local picture (a downloaded image attachment), decoded no wider than the screen needs.</summary>
public sealed class LocalImageConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static LocalImageConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string { Length: > 0 } path || !PictureFormat.IsPictureFile(path))
        {
            return null;
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 1280);
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Not a picture Avalonia can read: the card shows the file's name instead.
            return null;
        }
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
