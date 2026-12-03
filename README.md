# Git Auto Sync

A Windows tray app that commits and pushes a Git working tree every five minutes while your user session is running. It does not install a Windows service or open a console.

## Deploy

For an existing build, download a ZIP from **Releases**. Choose **framework-dependent** if the user machine has the .NET 10 Desktop Runtime, or **self-contained** if it does not. Extract the whole ZIP, then follow the user-machine setup below.

Run the publish commands from the repository root on a build machine with the **.NET 10 SDK**. The user machine does not need the SDK for either option. The examples target x64 Windows; use `win-arm64` and a matching output folder for native ARM64 Windows.

### Machines with .NET 10 Desktop Runtime

Publish a framework-dependent build. The user machine must have the **.NET 10 Desktop Runtime** for the target architecture. The base .NET Runtime alone does not include WinForms.

```powershell
dotnet publish .\src\GitAutoSync.csproj -c Release -r win-x64 --self-contained false -o .\publish\win-x64-framework-dependent
```

### Machines without .NET 10 Desktop Runtime

Publish a self-contained build. It bundles the required .NET runtime, so the user machine does not need a separate .NET installation.

```powershell
dotnet publish .\src\GitAutoSync.csproj -c Release -r win-x64 --self-contained true -o .\publish\win-x64-self-contained
```

### Set up either build on the user machine

1. Copy the **entire output folder**, not just `GitAutoSync.exe`, to a permanent location on the user machine. Neither build bundles Git. Install Git for Windows, make sure `git.exe` is on the signed-in user's `PATH`, and verify Git LFS is installed and initialized if the target repository uses it.
2. In the local working copy, check out the branch you want to sync and configure the user's Git commit name and email. A dedicated branch and working copy are recommended. Verify Git can push to the intended remote under the signed-in user's account without prompting. Use a credential helper or SSH keys rather than putting secrets in the remote URL. With SSH, the app uses OpenSSH in batch mode and requires the host key to be known.
3. Open PowerShell in the copied folder and launch with the repository root and remote name to sync whichever branch is checked out:

   ```powershell
   & .\GitAutoSync.exe 'C:\Repos\My Project' origin
   ```

   To restrict sync to one branch, pass its name as the third argument:

   ```powershell
   & .\GitAutoSync.exe 'C:\Repos\My Project' origin sync
   ```

4. Right-click the tray icon and choose **Sync now** to verify setup. Windows might show the icon in the overflow area. To start at sign-in, open `shell:startup` and add a shortcut whose target uses the full executable path followed by the same arguments.

## Build and release on GitHub

- Each push to `master` runs the Git integration checks and uploads both x64 builds under **Actions** → **Windows builds** → the completed run → **Artifacts**. These downloads expire under the repository's Actions retention policy.
- Push a version tag in `vMAJOR.MINOR.PATCH` format on a tested commit from `master` to publish both x64 ZIPs under **Releases**. The tagged commit must already contain the workflow files.

After confirming the intended commit is on the remote `master` branch, replace `v1.0.0` with the next version:

```powershell
git fetch origin master
git tag -a v1.0.0 origin/master -m "Release v1.0.0"
git push origin v1.0.0
```

The **Windows release** workflow rebuilds and tests the tagged commit before publishing. Release ZIPs do not expire under Actions artifact retention rules.

## Behavior

- Sync stages tracked changes and new non-ignored files, including changes you already staged. Review what the repository can publish before enabling sync. Pause before manually switching branches or performing other Git operations.
- Sync excludes regular Git files over 100 MiB and Git LFS files over 1 GB (1,000,000,000 bytes), while committing and pushing other changes. The check runs after staging, so Git or Git LFS may still cache skipped content locally. Skipped files stay on disk, and tracked files keep their previous committed version. The tray lists skipped files under **Last error** after sync. This does not fix oversized files already in commit history or change ignore rules.
- Automatic commits use the local date and 24-hour time in the message, for example `Automatic sync - 2026-12-03-09-47`.
- The app checks the current branch before staging on every run and pushes it to the same name on the specified remote. It refuses to sync with a detached HEAD or when the checked-out branch differs from the optional branch argument. It does not pull or force-push. If a push fails, the local commit remains and is retried the next time that branch syncs.
- The tray normally shows the cloud upload icon. If sync needs attention, it switches to the Windows warning icon and shows details under **Last error**. The menu shows the last successful push that updated the remote branch; an up-to-date push does not change it. Status is saved under `%LOCALAPPDATA%\GitAutoSync`.
- **Last push details** lists paths changed in the latest commit of the last successful push, including deletions. If a push sends multiple commits, only the latest is listed. An up-to-date or failed push leaves the previous list in place.
- **Pause** prevents new syncs; an in-progress sync finishes. **Resume** restarts the five-minute timer. **Exit** waits for an active sync to finish or time out.

## Verify

```powershell
dotnet run --project .\tests\GitAutoSync.Checks.csproj
```

The check uses temporary repositories and a local remote. It does not push to a network server.
