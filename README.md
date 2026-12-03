# Git Auto Sync

A Windows tray app that commits and pushes a Git working tree every five minutes while your user session is running. It does not install a Windows service or open a console.

## Set up

1. Install Git for Windows and make sure `git.exe` is on your `PATH`. From the repository root, build with the .NET 10 SDK:

   ```powershell
   dotnet publish .\src\GitAutoSync.csproj -c Release -o .\publish
   ```

2. Check out the branch you want to sync. A dedicated branch and working copy are recommended. Verify Git can push to the intended remote using your account without prompting. Use a credential helper or SSH keys rather than putting secrets in the remote URL. With SSH, the app uses OpenSSH in batch mode and requires the host key to be known.
3. Launch with the repository root and remote name to sync whichever branch is checked out:

   ```powershell
   & .\publish\GitAutoSync.exe 'C:\Repos\My Project' origin
   ```

   To restrict sync to one branch, pass its name as the third argument:

   ```powershell
   & .\publish\GitAutoSync.exe 'C:\Repos\My Project' origin sync
   ```

4. Right-click the tray icon and choose **Sync now** to verify setup. Windows might show the icon in the overflow area. To start at sign-in, open `shell:startup` and add a shortcut whose target uses the full executable path followed by the same arguments. Other machines need the .NET 10 Desktop Runtime for this publish.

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
