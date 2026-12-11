using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace CommuteCast.Infrastructure;

public record UpdateConfiguration(bool Enabled, string FeedFolder, string PublicKeyPem);
public record UpdateRelease(string Version, string FileName, string Sha256);

public static class ApplicationUpdates
{
    public static async Task<string?> StageAsync(string workspace, string currentVersion, CancellationToken ct = default)
    {
        var configPath = Path.Combine(workspace, "updates.json");
        if (!File.Exists(configPath)) return null;
        var config = JsonSerializer.Deserialize<UpdateConfiguration>(await File.ReadAllTextAsync(configPath, ct));
        if (config is null || !config.Enabled) return null;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(config.FeedFolder, "latest.json"), ct);
        var signature = await File.ReadAllBytesAsync(Path.Combine(config.FeedFolder, "latest.sig"), ct);
        using var key = RSA.Create();
        key.ImportFromPem(config.PublicKeyPem);
        if (!key.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new IOException("Release signature verification failed.");
        var release = JsonSerializer.Deserialize<UpdateRelease>(bytes) ?? throw new IOException("Missing release metadata.");
        if (!Version.TryParse(release.Version, out var next) || !Version.TryParse(currentVersion.Split('+')[0], out var current))
            throw new IOException("Update versions must be numeric major.minor.patch versions.");
        if (next <= current) return null;
        if (release.FileName != Path.GetFileName(release.FileName) || !release.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid release package name.");
        var root = Path.Combine(workspace, "update-downloads");
        Workspace.RejectReparsePoints(root);
        Directory.CreateDirectory(root);
        if (File.Exists(Path.Combine(root, "attempted-version.txt")) && await File.ReadAllTextAsync(Path.Combine(root, "attempted-version.txt"), ct) == release.Version) return null;
        var stage = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var zip = Path.Combine(stage, "release.zip");
            await using (var input = File.OpenRead(Path.Combine(config.FeedFolder, release.FileName)))
            await using (var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, ct);
            if (!string.Equals(await Workspace.HashFileAsync(zip, ct), release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Release download is incomplete or has changed.");
            var package = Path.Combine(stage, "package");
            ZipFile.ExtractToDirectory(zip, package);
            var manifest = await ReleasePackage.ValidateAsync(package, ct);
            if (manifest.AppVersion != release.Version) throw new IOException("Release version differs from signed metadata.");
            await File.WriteAllTextAsync(Path.Combine(stage, "version.txt"), release.Version, ct);
            return package;
        }
        catch { Directory.Delete(stage, true); throw; }
    }

    public static async Task RecordAttemptAsync(string package, string workspace)
    {
        var version = await File.ReadAllTextAsync(Path.Combine(Directory.GetParent(package)!.FullName, "version.txt"));
        await Workspace.AtomicWriteAsync(Path.Combine(workspace, "update-downloads", "attempted-version.txt"), version);
    }

    public static void CleanupDownloads(string workspace)
    {
        var root = Path.Combine(workspace, "update-downloads");
        if (!Directory.Exists(root)) return;
        Workspace.RejectReparsePoints(root);
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try
            {
                Workspace.RejectReparsePoints(directory);
                using (var available = new FileStream(Path.Combine(directory, "in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
                    Workspace.RejectReparsePoints(entry);
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task PublishAsync(string zip, string feed, string privateKey)
    {
        using var key = RSA.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(privateKey));
        var scratch = Path.Combine(Path.GetTempPath(), "CommuteCast-publish-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(zip, scratch);
            var manifest = await ReleasePackage.ValidateAsync(scratch);
            if (!Version.TryParse(manifest.AppVersion, out _)) throw new IOException("Use a numeric release version.");
            Directory.CreateDirectory(feed);
            var name = $"CommuteCast-{manifest.AppVersion}.zip";
            File.Copy(zip, Path.Combine(feed, name), false);
            var release = new UpdateRelease(manifest.AppVersion, name, await Workspace.HashFileAsync(Path.Combine(feed, name)));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(release);
            await File.WriteAllBytesAsync(Path.Combine(feed, "latest.sig"), key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            await Workspace.AtomicWriteAsync(Path.Combine(feed, "latest.json"), System.Text.Encoding.UTF8.GetString(bytes));
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }
}

