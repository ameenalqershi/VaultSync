using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using VaultSync.Core.Models;
using VaultSync.Core.Services;
using VaultSync.Core.Tests.TestSupport;
using Xunit;

namespace VaultSync.Core.Tests;

public sealed class StoredBackupQualificationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    [Theory]
    [InlineData(false, "intact")]
    [InlineData(false, "missing")]
    [InlineData(false, "modified")]
    [InlineData(true, "intact")]
    [InlineData(true, "missing")]
    [InlineData(true, "modified")]
    public async Task VerificationReportsExpectedFileFailuresWithoutChangingStoredPayload(
        bool archiveMode, string scenario)
    {
        string source = Directory.CreateDirectory(Path.Combine(_temp.Path, "source")).FullName;
        string destination = Directory.CreateDirectory(Path.Combine(_temp.Path, "backups")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(destination, "backup")).FullName;

        var repo = TestRepository.Create(Path.Combine(_temp.Path, "qualification.db"));
        int projectId = TestRepository.AddProject(repo, "Qualification", source);
        byte[] original = "original"u8.ToArray();
        byte[] stable = "unchanged"u8.ToArray();
        byte[] observed = scenario == "modified" ? "modified"u8.ToArray() : original;
        string expectedHash = Convert.ToHexString(SHA256.HashData(original));
        int snapshot = repo.CreateSnapshot(projectId, 2, original.Length + stable.Length);
        repo.InsertFiles(snapshot,
        [
            new FileEntry("data.bin", original.Length, DateTime.UtcNow, expectedHash),
            new FileEntry("nested/control.bin", stable.Length, DateTime.UtcNow,
                Convert.ToHexString(SHA256.HashData(stable)))
        ]);

        if (archiveMode)
        {
            using var zip = ZipFile.Open(
                Path.Combine(folder, BackupArchiveCryptoService.PlainArchiveFileName),
                ZipArchiveMode.Create);
            if (scenario != "missing")
            {
                using var entry = zip.CreateEntry("data.bin").Open();
                entry.Write(observed);
            }
            using var control = zip.CreateEntry("nested/control.bin").Open();
            control.Write(stable);
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(folder, "nested"));
            if (scenario != "missing")
                File.WriteAllBytes(Path.Combine(folder, "data.bin"), observed);
            File.WriteAllBytes(Path.Combine(folder, "nested", "control.bin"), stable);
        }

        string[] before = ObservePayload(folder);
        var backup = new Backup { ProjectId = projectId, SnapshotId = snapshot, Path = "backup" };
        var service = new VerifyService(repo, new HashService());

        VerifyResult result = Assert.IsType<VerifyResult>(
            await service.VerifyStoredBackupAsync(backup, destination));

        Assert.Equal(2, result.Checked);
        if (scenario == "intact")
        {
            Assert.Equal(2, result.Passed);
            Assert.Empty(result.Failures);
        }
        else
        {
            Assert.Equal(1, result.Passed);
            VerifyMismatch failure = Assert.Single(result.Failures);
            Assert.Equal("data.bin", failure.RelPath);
            Assert.Equal(scenario == "missing" ? "missing" : "hash-mismatch", failure.Reason);
            Assert.Equal(expectedHash, failure.Expected);
        }

        // Independent observation of the actual stored files, not the service's result.
        Assert.Equal(before, ObservePayload(folder));
    }

    [Fact]
    public async Task VerificationOfEncryptedBackupMetadataDoesNotClaimByteVerification()
    {
        string source = Directory.CreateDirectory(Path.Combine(_temp.Path, "source")).FullName;
        string destination = Directory.CreateDirectory(Path.Combine(_temp.Path, "backups")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(destination, "backup")).FullName;
        var repo = TestRepository.Create(Path.Combine(_temp.Path, "qualification.db"));
        int projectId = TestRepository.AddProject(repo, "Qualification", source);
        int snapshot = repo.CreateSnapshot(projectId, 0, 0);
        var backup = new Backup
        {
            ProjectId = projectId,
            SnapshotId = snapshot,
            Path = "backup",
            IsEncrypted = true
        };

        string[] before = ObservePayload(folder);
        Assert.Null(await new VerifyService(repo, new HashService())
            .VerifyStoredBackupAsync(backup, destination));
        Assert.Equal(before, ObservePayload(folder));
    }

    private static string[] ObservePayload(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/') + ":" +
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

    public void Dispose() => _temp.Dispose();
}
