using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using VaultSync.Core.Config;
using VaultSync.Core.Models;
using VaultSync.Core.Services;
using VaultSync.Core.Tests.TestSupport;
using VaultSync.UI.Services;
using Xunit;

namespace VaultSync.Core.Tests;

public sealed class FileRecoveryRoundTripQualificationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealBackupVerifyRestoreReturnsSavedGenerationRatherThanChangedSource(bool archiveMode)
    {
        using var root = new TempDirectory();
        string source = Directory.CreateDirectory(Path.Combine(root.Path, "source")).FullName;
        string backups = Directory.CreateDirectory(Path.Combine(root.Path, "backups")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(root.Path, "restored")).FullName;
        string witness = Directory.CreateDirectory(Path.Combine(root.Path, "witness")).FullName;
        string database = Path.Combine(root.Path, "qualification.db");

        Directory.CreateDirectory(Path.Combine(source, "nested"));
        File.WriteAllBytes(Path.Combine(source, "root.bin"),
            Enumerable.Range(0, 65537).Select(value => (byte)(value % 251)).ToArray());
        File.WriteAllText(Path.Combine(source, "nested", "document.txt"), "first generation");
        File.WriteAllBytes(Path.Combine(source, "empty.txt"), []);
        File.WriteAllText(Path.Combine(witness, "untouched.txt"), "independent witness");
        File.WriteAllText(Path.Combine(target, "root.bin"), "previous target contents");
        string[] expected = Observe(source);
        string[] witnessBefore = Observe(witness);

        var repo = TestRepository.Create(database);
        int projectId = TestRepository.AddProject(repo, "Recovery qualification", source, preset: string.Empty);
        Project project = repo.GetProjectById(projectId)!;
        var service = new BackupService(repo, configStore: new FixedConfigStore(database));

        BackupService.BackupRunResult created = await service.RunBackupAsync(
            project, backups, isAuto: false, useArchiveMode: archiveMode);
        Assert.False(created.Cancelled);
        Assert.False(created.SkippedForNoChanges);
        Assert.True(created.BackupId > 0);
        Backup backup = repo.GetBackupById(created.BackupId)!;
        string stored = Path.IsPathFullyQualified(backup.Path)
            ? backup.Path
            : Path.Combine(backups, backup.Path);

        // Match desktop deferred hashing while the independently observed
        // source generation is still unchanged.
        await new SnapshotService(repo, new HashService())
            .HashMissingFilesAsync(project, backup.SnapshotId);
        Assert.Equal(expected, Observe(source));

        // Subsequent source changes must not influence restoration.
        File.WriteAllText(Path.Combine(source, "nested", "document.txt"), "second generation");
        File.Delete(Path.Combine(source, "empty.txt"));
        File.WriteAllText(Path.Combine(source, "new.txt"), "not in this backup");
        string[] sourceAfter = Observe(source);
        string[] storedBefore = Observe(stored);
        VerifyResult verification = Assert.IsType<VerifyResult>(
            await new VerifyService(repo, new HashService()).VerifyStoredBackupAsync(backup, backups));
        Assert.Equal(3, verification.Checked);
        Assert.Equal(3, verification.Passed);
        Assert.Empty(verification.Failures);

        await RestoreExecutionService.RestoreAsync(stored, target, null,
            ["root.bin", "nested", "empty.txt"], null, CancellationToken.None);
        Assert.Equal(expected, Observe(target));
        Assert.Equal(storedBefore, Observe(stored));
        Assert.Equal(sourceAfter, Observe(source));
        Assert.Equal(witnessBefore, Observe(witness));
    }

    private static string[] Observe(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/') + ":" +
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

    private sealed class FixedConfigStore(string database) : IAppConfigStore
    {
        private readonly AppConfig _config = new();
        public bool WasConfigMissingOnFirstLoad => false;
        public AppConfig GetSnapshot() => _config;
        public AppConfig Load() => _config;
        public void Save(AppConfig value) { }
        public Task SaveAsync(AppConfig value, CancellationToken ct = default) => Task.CompletedTask;
        public string GetDefaultDbPath() => database;
        public string ResolveDbPath(AppConfig value = null) => database;
    }
}
