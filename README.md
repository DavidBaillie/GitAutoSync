# Git Auto Sync

A Windows tray app that commits and pushes a Git working tree every five minutes while your user session is running. It does not install a Windows service or open a console.

## Set up

1. Install Git for Windows and make sure `git.exe` is on your `PATH`. From the repository root, build with the .NET 10 SDK:

   ```powershell
   dotnet publish .\src\GitAutoSync.csproj -c Release -o .\publish
   ```

2. Check out the branch you want to sync. A dedicated branch and working copy are recommended. Verify Git can push to the intended remote using your account without prompting. Use a credential helper or SSH keys rather than putting secrets in the remote URL. With SSH, the app uses OpenSSH in batch mode and requires the host key to be known.
3. Launch with the repository root, remote name, and branch name:

   ```powershell
   & .\publish\GitAutoSync.exe 'C:\Repos\My Project' origin sync
   ```

4. Right-click the tray icon and choose **Sync now** to verify setup. Windows might show the icon in the overflow area. To start at sign-in, open `shell:startup` and add a shortcut whose target uses the full executable path followed by the same arguments. Other machines need the .NET 10 Desktop Runtime for this publish.

## Behavior

- Sync stages tracked changes and new non-ignored files, including changes you already staged. Review what the repository can publish before enabling sync. Pause before manually switching branches or performing other Git operations.
- The app checks the configured branch before staging and pushes only to the same named branch on the specified remote. It does not pull or force-push. If a push fails, the local commit remains and the next run retries it.
- The tray menu shows the last time this app successfully pushed a branch update. An up-to-date push does not change it. A warning icon and **Last error** show why the latest run failed; status is saved locally under `%LOCALAPPDATA%\GitAutoSync`.
- **Pause** prevents new syncs; an in-progress sync finishes. **Resume** restarts the five-minute timer. **Exit** waits for an active sync to finish or time out.

## Verify

```powershell
dotnet run --project .\tests\GitAutoSync.Checks.csproj
```

The check uses temporary repositories and a local remote. It does not push to a network server.
