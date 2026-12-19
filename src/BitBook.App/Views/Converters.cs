// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using BitBook.App.Services;
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;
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

/// <summary>
/// An avatar's photo from its local path (TODO 5.18): decoded small, as avatars are at most 72 px (twice that for sharp
/// screens), and only when the file really is a picture (the decoder throws on anything else).
/// </summary>
public sealed class AvatarImageConverter : IValueConverter
{
    /// <summary>The width photos are decoded to.</summary>
    public const int DecodeWidth = 160;

    /// <summary>The shared instance.</summary>
    public static AvatarImageConverter Instance { get; } = new();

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
            return Bitmap.DecodeToWidth(stream, DecodeWidth);
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Not a picture Avalonia can read: the initials stay.
            return null;
        }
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

/// <summary>
/// Where a download comes from (DESIGN.md §7.1, TODO 4.8): "from bb1abc…wxyz, direct" or "…, relayed", so a slow
/// download can be told apart from a relayed one.
/// </summary>
public sealed class TransferSourceConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static TransferSourceConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is TransferProgress t ? Describe(t) : null;
    }

    /// <summary>The source of <paramref name="t"/> in words.</summary>
    public static string Describe(TransferProgress t)
    {
        ArgumentNullException.ThrowIfNull(t);
        string who = t.ProviderIdentity.Length > 0 ? t.ProviderIdentity : t.Provider;
        string how = t.Connection switch
        {
            ConnectionKind.Direct => Strings.Direct,
            ConnectionKind.Relay => Strings.Relayed,
            _ => string.Empty,
        };
        return who.Length == 0 ? Strings.LookingForSource : string.Join(", ", new[] { Loc.Format(Strings.FromSource, Display.Abbreviate(who)), how }.Where(p => p.Length > 0));
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>A device's role in words (SPEC §3.2): a full device, an always-on node, or a storage device.</summary>
public sealed class DeviceRoleConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static DeviceRoleConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            DeviceRole.Node => Strings.RoleNode,
            DeviceRole.Storage => Strings.RoleStorage,
            _ => Strings.RoleFull,
        };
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
