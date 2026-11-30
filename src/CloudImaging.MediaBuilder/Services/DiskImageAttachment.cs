using System.Globalization;
using System.Management;

namespace CloudImaging.MediaBuilder.Services;

/// <summary>
/// Attaches and detaches ISO files in-process through the Windows Storage WMI provider, the API
/// behind Mount-DiskImage. Endpoint privilege managers such as CyberArk EPM can block the Media
/// Builder from starting powershell.exe, while a read-only ISO attach needs no administrator rights.
/// </summary>
internal static class DiskImageAttachment
{
    private const ushort ReadOnlyAccess = 3;

    /// <summary>
    /// Attaches <paramref name="isoPath"/> read-only unless it already is. Returns its root (e.g. <c>D:\</c>)
    /// and whether it was attached before, so the caller only detaches what it attached itself.
    /// </summary>
    public static Task<(string Root, bool WasAttached)> AttachReadOnlyAsync(string isoPath, CancellationToken ct) => Task.Run(async () =>
    {
        using var image = Open(isoPath);
        var wasAttached = image["Attached"] is true;
        if (!wasAttached)
        {
            using var parameters = image.GetMethodParameters("Mount");
            parameters["Access"] = ReadOnlyAccess;
            parameters["NoDriveLetter"] = false;
            using var result = image.InvokeMethod("Mount", parameters, null);
            var code = Convert.ToUInt32(result["ReturnValue"], CultureInfo.InvariantCulture);
            if (code != 0)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Windows could not mount the ISO (error {code})."));
            }
        }

        // The drive letter can follow the attach by a moment.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (DriveLetter(image) is { } letter)
            {
                return (letter + @":\", wasAttached);
            }

            await Task.Delay(200, ct);
        }

        throw new InvalidOperationException("Windows mounted the ISO but did not give it a drive letter.");
    }, ct);

    /// <summary>Detaches <paramref name="isoPath"/> when it is attached.</summary>
    public static Task DetachAsync(string isoPath) => Task.Run(() =>
    {
        using var image = Open(isoPath);
        if (image["Attached"] is true)
        {
            using var result = image.InvokeMethod("Dismount", null, null);
        }
    });

    /// <summary>WMI path of the ISO's MSFT_DiskImage; backslashes are escaped inside the quoted key.</summary>
    internal static string ObjectPath(string isoPath) =>
        $@"\\.\root\Microsoft\Windows\Storage:MSFT_DiskImage.ImagePath=""{isoPath.Replace(@"\", @"\\", StringComparison.Ordinal)}"",StorageType=1";

    private static ManagementObject Open(string isoPath)
    {
        var image = new ManagementObject(ObjectPath(isoPath));
        try
        {
            image.Get();
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static char? DriveLetter(ManagementObject image)
    {
        using var volumes = image.GetRelated("MSFT_Volume");
        foreach (ManagementObject volume in volumes)
        {
            using (volume)
            {
                if (volume["DriveLetter"] is char letter && char.IsAsciiLetter(letter))
                {
                    return letter;
                }
            }
        }

        return null;
    }
}
