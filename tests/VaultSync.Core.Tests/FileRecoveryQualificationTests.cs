using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using VaultSync.Core.Services;
using VaultSync.Core.Tests.TestSupport;
using VaultSync.UI.Services;
using Xunit;

namespace VaultSync.Core.Tests;

public sealed class FileRecoveryQualificationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RestorePreservesIndependentManifestAndRollsBackOnCancellation(
        bool archiveMode, bool cancelDuringApply)
    {
        using var sandbox = new TempDirectory();
        string source = Directory.CreateDirectory(Path.Combine(sandbox.Path, "backup")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(sandbox.Path, "restore")).FullName;
        string witness = Directory.CreateDirectory(Path.Combine(sandbox.Path, "witness")).FullName;

        var payload = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["existing.bin"] = "new content"u8.ToArray(),
            ["nested/empty.bin"] = [],
            ["nested/بيانات.bin"] = Enumerable.Range(0, 65539).Select(i => (byte)(i % 251)).ToArray(),
            ["nested/deeper/text.txt"] = "line one\nline two\n"u8.ToArray()
        };
        byte[] previous = "previous content"u8.ToArray();
        byte[] unrelated = "preserve unrelated file"u8.ToArray();
        File.WriteAllBytes(Path.Combine(target, "existing.bin"), previous);
        File.WriteAllBytes(Path.Combine(target, "unrelated.txt"), unrelated);
        File.WriteAllBytes(Path.Combine(witness, "witness.bin"), "outside target"u8.ToArray());

        if (archiveMode)
        {
            using var zip = ZipFile.Open(
                Path.Combine(source, BackupArchiveCryptoService.PlainArchiveFileName),
                ZipArchiveMode.Create);
            foreach (var pair in payload)
            {
                using Stream entry = zip.CreateEntry(pair.Key).Open();
                entry.Write(pair.Value);
            }
        }
        else
        {
            foreach (var pair in payload)
            {
                string path = Path.Combine(source, pair.Key.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, pair.Value);
            }
        }

        string[] sourceBefore = Manifest(source);
        string[] targetBefore = Manifest(target);
        string[] witnessBefore = Manifest(witness);
        using var cancellation = new CancellationTokenSource();
        bool applyObserved = false;

        Task Restore() => RestoreExecutionService.RestoreAsync(
            source, target, encryptionPassword: null, selectedTopLevelTargets: null,
            update =>
            {
                // Archive extraction occupies 0–75%; cancel only during target apply.
                if (update.Percent <= (archiveMode ? 75 : 0))
                    return;
                applyObserved = true;
                if (cancelDuringApply)
                    cancellation.Cancel();
            },
            cancellation.Token);

        if (cancelDuringApply)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Restore);
            Assert.True(applyObserved);
            Assert.Equal(targetBefore, Manifest(target));
            Assert.Empty(Directory.GetDirectories(target));
        }
        else
        {
            await Restore();
            Assert.True(applyObserved);
            string[] expected = payload
                .Select(pair => Entry(pair.Key, pair.Value))
                .Append(Entry("unrelated.txt", unrelated))
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(expected, Manifest(target));
        }

        Assert.Equal(sourceBefore, Manifest(source));
        Assert.Equal(witnessBefore, Manifest(witness));
    }

    private static string Entry(string relativePath, byte[] content) =>
        relativePath + ":" + content.Length + ":" + Convert.ToHexString(SHA256.HashData(content));

    private static string[] Manifest(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => Entry(Path.GetRelativePath(directory, path).Replace('\\', '/'), File.ReadAllBytes(path)))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
}
