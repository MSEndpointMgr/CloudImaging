using System.IO;
using CloudImaging.Contracts.Models;
using CloudImaging.MediaBuilder.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CloudImaging.MediaBuilder.Tests;

/// <summary>What Home reads from the single-slot boot image cache.</summary>
public sealed class BootImageCacheServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ci-mb-cache-" + Guid.NewGuid().ToString("N"));

    private string CacheDir => Path.Combine(_root, "Cache");

    public BootImageCacheServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ReadCached_IsNull_WhenNothingIsCached()
    {
        CreateCache().ReadCached().Should().BeNull();
    }

    [Fact]
    public async Task ReadCached_ReturnsWhatWasSaved()
    {
        var wim = Path.Combine(_root, "boot.wim");
        await File.WriteAllBytesAsync(wim, new byte[1234]);
        var cache = CreateCache();
        var before = DateTimeOffset.UtcNow;

        await cache.SaveAsync(wim, Guid.NewGuid(), "2026.11.20.1", "abc", MachineArchitecture.Arm64, BootImageBase.WindowsRE);
        var cached = cache.ReadCached();

        cached.Should().NotBeNull();
        cached!.Version.Should().Be("2026.11.20.1");
        cached.SizeBytes.Should().Be(1234);
        cached.Architecture.Should().Be(MachineArchitecture.Arm64);
        cached.Base.Should().Be(BootImageBase.WindowsRE);
        cached.CachedAt.Should().BeOnOrAfter(before);
    }

    [Fact]
    public async Task ReadCached_LeavesArchitectureAndBaseEmpty_ForAnEntryWrittenBeforeTheyWereRecorded()
    {
        Directory.CreateDirectory(CacheDir);
        await File.WriteAllBytesAsync(Path.Combine(CacheDir, "image.wim"), new byte[10]);
        await File.WriteAllTextAsync(Path.Combine(CacheDir, "metadata.json"),
            """{"BootImageId":"6f1c2a7e-0c7b-4a52-9b0e-3f6d2c1e8a90","Version":"2026.10.1.1","Sha256Hash":"abc","SizeBytes":10,"CachedAt":"2026-10-01T08:00:00+00:00"}""");

        var cached = CreateCache().ReadCached();

        cached.Should().NotBeNull();
        cached!.Version.Should().Be("2026.10.1.1");
        cached.Architecture.Should().BeNull();
        cached.Base.Should().BeNull();
    }

    [Fact]
    public async Task ReadCached_IsNull_WhenTheMetadataIsUnreadable()
    {
        Directory.CreateDirectory(CacheDir);
        await File.WriteAllBytesAsync(Path.Combine(CacheDir, "image.wim"), new byte[10]);
        await File.WriteAllTextAsync(Path.Combine(CacheDir, "metadata.json"), "{ not json");

        CreateCache().ReadCached().Should().BeNull();
    }

    private BootImageCacheService CreateCache() => new(CacheDir, NullLogger<BootImageCacheService>.Instance);
}
