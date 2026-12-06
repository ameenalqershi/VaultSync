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

public sealed class SelectiveRecoveryQualificationTests
{
    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "success")]
    [InlineData(false, "missing-selection")]
    [InlineData(true, "missing-selection")]
    [InlineData(false, "apply-error")]
    [InlineData(true, "apply-error")]
    public async Task SelectedRestoreProtectsUnselectedFilesAndRollsBackApplyErrors(
        bool archiveMode, string scenario)
    {
        using var sandbox = new TempDirectory();
        string source = Directory.CreateDirectory(Path.Combine(sandbox.Path, "backup")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(sandbox.Path, "restore")).FullName;
        string witness = Directory.CreateDirectory(Path.Combine(sandbox.Path, "witness")).FullName;

        var payload = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["selected/existing.bin"] = "saved generation"u8.ToArray(),
            ["selected/new.bin"] = Enumerable.Range(0, 8193).Select(i => (byte)(i % 251)).ToArray(),
            ["excluded/existing.bin"] = "must not overwrite"u8.ToArray(),
            ["excluded/new.bin"] = "must not create"u8.ToArray(),
            ["top.bin"] = "selected top-level file"u8.ToArray()
        };
        if (archiveMode)
        {
            using var zip = ZipFile.Open(
                Path.Combine(source, BackupArchiveCryptoService.PlainArchiveFileName), ZipArchiveMode.Create);
            foreach (var pair in payload)
            {
                using Stream entry = zip.CreateEntry(pair.Key).Open();
                entry.Write(pair.Value);
            }
        }
        else
        {
            foreach (var pair in payload)
                Write(source, pair.Key, pair.Value);
        }

        Write(target, "selected/existing.bin", "previous target generation"u8.ToArray());
        Write(target, "excluded/existing.bin", "independent excluded contents"u8.ToArray());
        Write(target, "unrelated.bin", "unrelated contents"u8.ToArray());
        Write(witness, "outside.bin", "external witness"u8.ToArray());

        string[] sourceBefore = Manifest(source);
        string[] targetBefore = Manifest(target);
        string[] witnessBefore = Manifest(witness);
        string[] selected = scenario == "missing-selection"
            ? ["selected", "missing", "top.bin"]
            : ["selected", "top.bin"];
        bool injected = false;

        Task Restore() => RestoreExecutionService.RestoreAsync(
            source, target, encryptionPassword: null, selectedTopLevelTargets: selected,
            progress: update =>
            {
                if (scenario != "apply-error" || update.Percent <= (archiveMode ? 75 : 0))
                    return;

                injected = true;
                throw new IOException("Injected apply callback failure");
            },
            cancellationToken: CancellationToken.None);

        if (scenario == "missing-selection")
        {
            await Assert.ThrowsAsync<InvalidDataException>(Restore);
            Assert.Equal(targetBefore, Manifest(target));
        }
        else if (scenario == "apply-error")
        {
            IOException error = await Assert.ThrowsAsync<IOException>(Restore);
            Assert.True(injected);
            Assert.Equal("Injected apply callback failure", error.Message);
            Assert.Equal(targetBefore, Manifest(target));
        }
        else
        {
            await Restore();
            var expected = payload
                .Where(pair => pair.Key.StartsWith("selected/", StringComparison.Ordinal) || pair.Key == "top.bin")
                .Select(pair => Entry(pair.Key, pair.Value))
                .Append(Entry("excluded/existing.bin", "independent excluded contents"u8.ToArray()))
                .Append(Entry("unrelated.bin", "unrelated contents"u8.ToArray()))
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(expected, Manifest(target));
        }

        Assert.Equal(sourceBefore, Manifest(source));
        Assert.Equal(witnessBefore, Manifest(witness));
    }

    private static void Write(string root, string relative, byte[] bytes)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static string Entry(string relativePath, byte[] content) =>
        relativePath + ":" + content.Length + ":" + Convert.ToHexString(SHA256.HashData(content));

    private static string[] Manifest(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Entry(Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllBytes(path)))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
}
