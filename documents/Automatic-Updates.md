# Automatic Windows desktop updates

Installed Windows desktop instances check a signed OneDrive release feed at startup and every 15 minutes. Portable and development builds do not update themselves.

## Publisher setup

Use PowerShell 7 to generate an RSA key pair once. Store the private key outside OneDrive and source control.

    $key = [Security.Cryptography.RSA]::Create(3072)
    [IO.File]::WriteAllText('publisher-private.pem', $key.ExportRSAPrivateKeyPem())
    [IO.File]::WriteAllText('publisher-public.pem', $key.ExportSubjectPublicKeyInfoPem())
    $key.Dispose()

Set the numeric Version in Directory.Build.props before publishing. Build using scripts/Publish-Portable.ps1, then publish the ZIP using the built maintenance executable.

    CommuteCast.Maintenance.exe publish-update <zip> <OneDrive release folder> <private PEM file>

Release ZIP names are immutable. Publishing an existing version fails. Feed signature/package mismatches during OneDrive synchronization are retried at the next check.

## Each PC

Install the complete package through the existing setup flow first. Use PowerShell 7 to run scripts/Enable-AutomaticUpdates.ps1 with -FeedFolder and -PublicKeyFile. Use -Workspace for a nondefault private workspace. Each PC must already sync the chosen OneDrive folder. Set Enabled to false in the private workspace's updates.json to disable updates.

Workers pause future dispatch and finish active generation before shutdown. User operations settle, drafts save, and the normal dispatch preference is restored. A separate maintenance process waits for desktop exit, installs through the existing transactional installer and launches the installed app.

Startup after initialization cleans downloaded distributions where file locks permit. Active and previous installed releases and rollback snapshots are retained. A failed activation is suppressed using update-downloads/attempted-version.txt. Remove that file to deliberately retry after resolving the failure. Errors are recorded in application logs. An activated release that cannot start requires the existing explicit recovery/rollback workflow.

The web host, Android app and speech containers are deployed separately. Releases must retain remote job format compatibility during a staggered rollout. Live acceptance should include two PCs, an active narration, a saved draft, interrupted synchronization, and a failed install.

The window title and worker roster show the application version. After initialization, update-health.json records the version and ready time. The updater waits up to two minutes for that report and writes update-result.json. A locked updater download is retained until a later check can clean it up.
