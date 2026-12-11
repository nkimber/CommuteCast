using System.Security.Cryptography;
using System.Text.Json;
using CommuteCast.Infrastructure;

namespace CommuteCast.Tests;

public class ApplicationUpdatesTests
{
    [Fact]
    public async Task PublishedPackageStagesAndAttemptSuppressesRetry()
    {
        using var test = new TestWorkspace();
        using var rsa = RSA.Create(2048);
        var source = await InstallationTests.PackageAsync(test, "update");
        var zip = Path.Combine(test.Parent, "release.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(source, zip);
        var privateKey = Path.Combine(test.Parent, "private.pem");
        await File.WriteAllTextAsync(privateKey, rsa.ExportRSAPrivateKeyPem());
        var feed = Path.Combine(test.Parent, "feed");
        await ApplicationUpdates.PublishAsync(zip, feed, privateKey);
        await File.WriteAllTextAsync(Path.Combine(test.Workspace.Root, "updates.json"),
            JsonSerializer.Serialize(new UpdateConfiguration(true, feed, rsa.ExportSubjectPublicKeyInfoPem())));
        var staged = await ApplicationUpdates.StageAsync(test.Workspace.Root, "0.0.0");
        Assert.NotNull(staged);
        await ReleasePackage.ValidateAsync(staged);
        await ApplicationUpdates.RecordAttemptAsync(staged, test.Workspace.Root);
        Assert.Null(await ApplicationUpdates.StageAsync(test.Workspace.Root, "0.0.0"));
        ApplicationUpdates.CleanupDownloads(test.Workspace.Root);
        Assert.False(Directory.Exists(staged));
    }
    [Fact]
    public async Task MissingConfigurationDisablesUpdates()
    {
        using var test = new TestWorkspace();
        Assert.Null(await ApplicationUpdates.StageAsync(test.Workspace.Root, "0.1.0"));
    }

    [Fact]
    public async Task SignedOlderReleaseDoesNotDownloadAndTamperingIsRejected()
    {
        using var test = new TestWorkspace();
        using var rsa = RSA.Create(2048);
        var feed = Path.Combine(test.Parent, "feed");
        Directory.CreateDirectory(feed);
        await File.WriteAllTextAsync(Path.Combine(test.Workspace.Root, "updates.json"),
            JsonSerializer.Serialize(new UpdateConfiguration(true, feed, rsa.ExportSubjectPublicKeyInfoPem())));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new UpdateRelease("0.1.0", "missing.zip", "unused"));
        await File.WriteAllBytesAsync(Path.Combine(feed, "latest.json"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(feed, "latest.sig"),
            rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        Assert.Null(await ApplicationUpdates.StageAsync(test.Workspace.Root, "0.2.0"));
        await File.AppendAllTextAsync(Path.Combine(feed, "latest.json"), " ");
        await Assert.ThrowsAsync<IOException>(() => ApplicationUpdates.StageAsync(test.Workspace.Root, "0.2.0"));
    }

    [Fact]
    public async Task SignedPathTraversalIsRejected()
    {
        using var test = new TestWorkspace();
        using var rsa = RSA.Create(2048);
        var feed = Path.Combine(test.Parent, "feed");
        Directory.CreateDirectory(feed);
        await File.WriteAllTextAsync(Path.Combine(test.Workspace.Root, "updates.json"),
            JsonSerializer.Serialize(new UpdateConfiguration(true, feed, rsa.ExportSubjectPublicKeyInfoPem())));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new UpdateRelease("9.0.0", "../outside.zip", "unused"));
        await File.WriteAllBytesAsync(Path.Combine(feed, "latest.json"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(feed, "latest.sig"),
            rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        await Assert.ThrowsAsync<IOException>(() => ApplicationUpdates.StageAsync(test.Workspace.Root, "0.2.0"));
    }
}
