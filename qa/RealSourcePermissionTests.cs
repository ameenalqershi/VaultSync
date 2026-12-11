using System;
using System.IO;
using System.Threading.Tasks;
using VaultSync.Core.Models;
using VaultSync.Core.Services;
using VaultSync.Core.Tests.TestSupport;
using Xunit;

namespace VaultSync.Core.Tests;

public sealed class RealSourcePermissionTests
{
    [Fact]
    public async Task RealUnixReadDenialDoesNotPublishReferenceAndRestoredAccessPermitsHashing()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("This qualification requires Linux.");
        using var root = new TempDirectory();
        string source = Directory.CreateDirectory(Path.Combine(root.Path, "source")).FullName;
        string file = Path.Combine(source, "generation.bin");
        File.WriteAllBytes(file, "independent original bytes"u8.ToArray());
        var repo = TestRepository.Create(Path.Combine(root.Path, "qa.db"));
        int id = TestRepository.AddProject(repo, "Permission QA", source, preset: string.Empty);
        Project project = repo.GetProjectById(id)!;
        var service = new SnapshotService(repo, new HashService());
        int snapshot = await service.CreateSnapshotAsync(project, fullHash: true, hashNow: false);
        Assert.True(string.IsNullOrWhiteSpace(Assert.Single(repo.GetFilesForSnapshot(snapshot)).HashSha256));
        UnixFileMode original = File.GetUnixFileMode(file);
        try
        {
            File.SetUnixFileMode(file, UnixFileMode.None);
            // Prove the OS actually denies this process; never accept an ineffective fixture.
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(file));
            Assert.Equal(0, await service.HashMissingFilesAsync(project, snapshot));
            Assert.True(string.IsNullOrWhiteSpace(Assert.Single(repo.GetFilesForSnapshot(snapshot)).HashSha256));
        }
        finally { File.SetUnixFileMode(file, original); }
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("independent original bytes"u8));
        Assert.Equal(1, await service.HashMissingFilesAsync(project, snapshot));
        Assert.Equal(expected, Assert.Single(repo.GetFilesForSnapshot(snapshot)).HashSha256, ignoreCase: true);
    }
}
