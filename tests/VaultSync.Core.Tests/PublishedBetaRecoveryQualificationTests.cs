using System;
using System.Collections.Generic;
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

public sealed class PublishedBetaRecoveryQualificationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreeGenerationsPreserveIndependentManifestsAndHistoricalRestores(bool archiveMode)
    {
        if (Environment.GetEnvironmentVariable("VS_SOURCE_CONTROL") != "1")
        {
            AssertPublishedBinary(typeof(BackupService).Assembly.Location, "VS_PUBLISHED_CORE_SHA256");
            AssertPublishedBinary(typeof(RestoreExecutionService).Assembly.Location, "VS_PUBLISHED_UI_SHA256");
        }
        var observed = new List<string>();
        using var root = new TempDirectory();
        string source = Directory.CreateDirectory(Path.Combine(root.Path, "source")).FullName;
        string backups = Directory.CreateDirectory(Path.Combine(root.Path, "backups")).FullName;
        string witness = Directory.CreateDirectory(Path.Combine(root.Path, "witness")).FullName;
        string database = Path.Combine(root.Path, "qualification.db");
        File.WriteAllText(Path.Combine(witness, "outside.txt"), "independent witness");
        string[] witnessBefore = Manifest(witness);
        DateTime epoch = DateTime.UtcNow.AddHours(-2);
        var random = new Random(742903);
        for (int index = 0; index < 512; index++)
        {
            string folder = Directory.CreateDirectory(Path.Combine(source, "files", $"group-{index % 16:D2}")).FullName;
            byte[] bytes = new byte[1024 + index % 3072];
            random.NextBytes(bytes);
            string path = Path.Combine(folder, $"file-{index:D4}.bin");
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, epoch);
        }

        string big = Path.Combine(source, "large.bin");
        byte[] large = new byte[16 * 1024 * 1024];
        random.NextBytes(large);
        File.WriteAllBytes(big, large);
        File.SetLastWriteTimeUtc(big, epoch);
        var repo = TestRepository.Create(database);
        int id = TestRepository.AddProject(repo, "Multi-generation recovery qualification", source, preset: string.Empty);
        Project project = repo.GetProjectById(id)!;
        var service = new BackupService(repo, configStore: new FixedConfigStore(database));
        var snapshots = new SnapshotService(repo, new HashService());
        var history = new List<(Backup Backup, string[] Manifest, string[] StoredManifest)>();

        for (int generation = 0; generation < 3; generation++)
        {
            if (generation > 0)
            {
                string changed = Path.Combine(source, "files", "group-00", "file-0000.bin");
                byte[] bytes = File.ReadAllBytes(changed);
                bytes[0] ^= (byte)generation;
                File.WriteAllBytes(changed, bytes);
                File.SetLastWriteTimeUtc(changed, epoch.AddMinutes(generation * 5));
                using (var stream = new FileStream(big, FileMode.Open, FileAccess.Write))
                {
                    stream.Position = generation * 1024 * 1024;
                    stream.WriteByte((byte)(large[generation * 1024 * 1024] ^ 0xff));
                }
                File.SetLastWriteTimeUtc(big, epoch.AddMinutes(generation * 5));
                string removed = Path.Combine(source, "files", $"group-{generation:D2}", $"file-{generation:D4}.bin");
                File.Delete(removed);
                string added = Path.Combine(source, "files", "group-00", $"new-{generation}.bin");
                File.WriteAllText(added, $"new content for generation {generation}");
                File.SetLastWriteTimeUtc(added, epoch.AddMinutes(generation * 5));
            }

            string[] expected = Manifest(source);
            Assert.Equal(513, expected.Length);
            BackupService.BackupRunResult run = await service.RunBackupAsync(
                project, backups, isAuto: false, useArchiveMode: archiveMode, fullSnapshotHash: false);
            Assert.False(run.Cancelled);
            Assert.True(run.BackupId > 0);
            Backup backup = repo.GetBackupById(run.BackupId)!;
            Assert.DoesNotContain(history, entry => entry.Backup.SnapshotId == backup.SnapshotId);
            await snapshots.HashMissingFilesAsync(project, backup.SnapshotId);
            var verification = Assert.IsType<VerifyResult>(
                await new VerifyService(repo, new HashService()).VerifyStoredBackupAsync(backup, backups));
            string stored = ResolveStored(backup, backups);
            observed.Add($"generation={generation} archive={archiveMode} checked={verification.Checked} passed={verification.Passed} expected={expected.Length}");
            foreach (var failure in verification.Failures)
                observed.Add($"generation={generation} path={failure.RelPath} reason={failure.Reason}");
            string immediate = Directory.CreateDirectory(Path.Combine(root.Path, $"immediate-{generation}")).FullName;
            await RestoreExecutionService.RestoreAsync(stored, immediate, null, ["files", "large.bin"], null, CancellationToken.None);
            string[] actual = Manifest(immediate);
            foreach (string missing in expected.Except(actual))
                observed.Add($"generation={generation} missing-or-changed={missing}");
            foreach (string extra in actual.Except(expected))
                observed.Add($"generation={generation} unexpected-or-changed={extra}");
            if (verification.Checked != expected.Length || verification.Passed != expected.Length || verification.Failures.Count != 0 || !expected.SequenceEqual(actual))
                observed.Add("QUALIFICATION_MISMATCH");
            history.Add((backup, expected, Manifest(stored)));
            Assert.Equal(expected, Manifest(source));
        }

        string[] finalSource = Manifest(source);
        foreach (var entry in history)
        {
            string stored = ResolveStored(entry.Backup, backups);
            Assert.Equal(entry.StoredManifest, Manifest(stored));
            var verification = Assert.IsType<VerifyResult>(
                await new VerifyService(repo, new HashService()).VerifyStoredBackupAsync(entry.Backup, backups));
            if (verification.Checked != entry.Manifest.Length || verification.Passed != entry.Manifest.Length || verification.Failures.Count != 0)
            {
                observed.Add($"historical snapshot={entry.Backup.SnapshotId} checked={verification.Checked} passed={verification.Passed}");
                foreach (var failure in verification.Failures)
                    observed.Add($"historical path={failure.RelPath} reason={failure.Reason}");
                observed.Add("QUALIFICATION_MISMATCH");
            }
            string target = Directory.CreateDirectory(Path.Combine(root.Path, $"restore-{entry.Backup.SnapshotId}")).FullName;
            await RestoreExecutionService.RestoreAsync(stored, target, null, ["files", "large.bin"], null, CancellationToken.None);
            string[] restored = Manifest(target);
            if (!entry.Manifest.SequenceEqual(restored))
            {
                observed.AddRange(entry.Manifest.Except(restored).Select(v => $"historical missing-or-changed={v}"));
                observed.AddRange(restored.Except(entry.Manifest).Select(v => $"historical unexpected-or-changed={v}"));
                observed.Add("QUALIFICATION_MISMATCH");
            }
            Assert.Equal(entry.StoredManifest, Manifest(stored));
        }

        Assert.Equal(finalSource, Manifest(source));
        Assert.Equal(witnessBefore, Manifest(witness));
        string evidence = Environment.GetEnvironmentVariable("VS_RECOVERY_EVIDENCE");
        if (!string.IsNullOrEmpty(evidence))
        {
            Directory.CreateDirectory(evidence);
            File.WriteAllLines(Path.Combine(evidence, archiveMode ? "zip.txt" : "folder.txt"), observed);
        }
        Assert.DoesNotContain("QUALIFICATION_MISMATCH", observed);
    }

    private static void AssertPublishedBinary(string path, string variable)
    {
        string expected = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrWhiteSpace(expected));
        using var stream = File.OpenRead(path);
        Assert.Equal(expected.ToUpperInvariant(), Convert.ToHexString(SHA256.HashData(stream)));
        Console.WriteLine($"Verified loaded published binary: {Path.GetFileName(path)} {expected}");
    }

    private static string ResolveStored(Backup backup, string root) =>
        Path.IsPathFullyQualified(backup.Path) ? backup.Path : Path.Combine(root, backup.Path);

    private static string[] Manifest(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path =>
            {
                using var stream = File.OpenRead(path);
                return Path.GetRelativePath(root, path).Replace('\\', '/') + ":" + stream.Length + ":" +
                    Convert.ToHexString(SHA256.HashData(stream));
            })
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
