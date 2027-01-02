using CloudImaging.Client.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CloudImaging.Client.Tests;

public sealed class SystemRestartServiceTests
{
    [Fact]
    public void RestartCommand_UsesWindowsPeUtility()
    {
        var startInfo = SystemRestartService.CreateRestartProcessStartInfo();

        startInfo.FileName.Should().Be("wpeutil.exe");
        startInfo.Arguments.Should().Be("Reboot");
        startInfo.UseShellExecute.Should().BeFalse();
        startInfo.CreateNoWindow.Should().BeTrue();
    }

    [Fact]
    public void NextBoot_IsTheBootOptionThisSessionStartedFrom()
    {
        byte[]? written = null;
        uint writtenAttributes = 0;
        var service = new SystemRestartService(NullLogger<SystemRestartService>.Instance, () => true,
            (string name, byte[] buffer, out int error) =>
            {
                name.Should().Be("BootCurrent");
                buffer[0] = 0x03;
                buffer[1] = 0x00;
                error = 0;
                return 2;
            },
            (string name, byte[] value, uint attributes, out int error) =>
            {
                name.Should().Be("BootNext");
                written = [.. value];
                writtenAttributes = attributes;
                error = 0;
                return true;
            });

        service.PointNextBootAtThisBootDevice().Should().Be((ushort)3);

        written.Should().Equal(0x03, 0x00);
        writtenAttributes.Should().Be(0x7u, "BootNext is non-volatile with boot service and runtime access");
    }

    [Fact]
    public void NextBoot_IsLeftToTheBootOrder_WhenTheFirmwareCannotSayWhereThisSessionStarted()
    {
        var wrote = false;
        var service = new SystemRestartService(NullLogger<SystemRestartService>.Instance, () => true,
            (string _, byte[] _, out int error) =>
            {
                // ERROR_INVALID_FUNCTION: what Windows returns on a device started in legacy BIOS mode.
                error = 1;
                return 0;
            },
            (string _, byte[] _, uint _, out int error) =>
            {
                wrote = true;
                error = 0;
                return true;
            });

        service.PointNextBootAtThisBootDevice().Should().BeNull();

        wrote.Should().BeFalse();
    }
}