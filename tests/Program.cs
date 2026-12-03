using System.Globalization;
using GitAutoSync;

string root = Directory.CreateTempSubdirectory("git-auto-sync-").FullName;
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    string repo = Directory.CreateDirectory(Path.Combine(root, "working copy")).FullName;
    string remote = Directory.CreateDirectory(Path.Combine(root, "local remote.git")).FullName;
    var sync = new GitSync(repo, "origin", "sync");
    string hooks = Directory.CreateDirectory(Path.Combine(root, "empty-hooks")).FullName;
    Task<string> GitAsync(string directory, params string[] args) =>
        sync.RunGitAsync(directory, timeout.Token, ["-c", $"core.hooksPath={hooks}", .. args]);

    await GitAsync(remote, "init", "--bare");
    await GitAsync(repo, "init", "--initial-branch=sync");
    await GitAsync(repo, "config", "core.hooksPath", hooks);
    await GitAsync(repo, "config", "commit.gpgSign", "false");
    await GitAsync(repo, "config", "user.name", "Integration Check");
    await GitAsync(repo, "config", "user.email", "integration@example.invalid");
    await GitAsync(repo, "remote", "add", "origin", remote);
    File.WriteAllText(Path.Combine(repo, ".gitignore"), "private.txt\n");
    File.WriteAllText(Path.Combine(repo, "private.txt"), "not for Git");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "first");
    File.WriteAllText(Path.Combine(repo, "remove.txt"), "delete on the next sync");
    const string oversizedLfs = "oversized [video].mp4";
    const string boundaryLfs = "at-limit.mp4";
    string LfsPointer(long bytes) =>
        FormattableString.Invariant($"version https://git-lfs.github.com/spec/v1\noid sha256:{new string('a', 64)}\nsize {bytes}\n");
    File.WriteAllText(Path.Combine(repo, oversizedLfs), LfsPointer(1_000_000_001));
    File.WriteAllText(Path.Combine(repo, boundaryLfs), LfsPointer(1_000_000_000));

    var initial = await sync.RunAsync(timeout.Token);
    Check(initial.Pushed && initial.Warning?.Contains(oversizedLfs, StringComparison.Ordinal) == true,
        "An initial commit should push eligible files and report the oversized LFS file.");
    Check((await GitAsync(remote, "ls-tree", "refs/heads/sync", "--", oversizedLfs)).Length == 0 &&
        File.ReadAllText(Path.Combine(repo, oversizedLfs)) == LfsPointer(1_000_000_001),
        "An oversized LFS file must stay on disk but not enter the commit.");
    Check(await GitAsync(remote, "show", $"refs/heads/sync:{boundaryLfs}") == LfsPointer(1_000_000_000),
        "An LFS pointer declaring exactly 1 GB should be committed.");
    string subject = (await GitAsync(remote, "log", "-1", "--format=%s", "refs/heads/sync")).TrimEnd();
    Check(DateTime.TryParseExact(subject, "'Automatic sync - 'yyyy-MM-dd-HH-mm",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "The commit subject should include a timestamp in year-month-day-hour-minute format.");
    Check((await GitAsync(remote, "show", "refs/heads/sync:work.txt")) == "first", "New files should be pushed.");
    Check(!(await GitAsync(remote, "ls-tree", "-r", "--name-only", "refs/heads/sync")).Contains("private.txt"),
        "Ignored files must not be pushed.");
    var unchanged = await sync.RunAsync(timeout.Token);
    Check(!unchanged.Pushed && unchanged.Files is null, "An up-to-date push should not report new push details.");
    File.Delete(Path.Combine(repo, oversizedLfs));

    await GitAsync(repo, "switch", "-c", "another");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "second");
    File.Delete(Path.Combine(repo, "remove.txt"));
    await ExpectFailureAsync("Expected branch");
    Check((await GitAsync(repo, "diff", "--cached", "--name-only")).Length == 0,
        "Wrong-branch runs must not stage changes.");
    await GitAsync(repo, "switch", "sync");

    await GitAsync(repo, "config", "user.name", "");
    await ExpectFailureAsync("Git commit failed");
    await GitAsync(repo, "config", "user.name", "Integration Check");
    File.WriteAllText(Path.Combine(repo, "earlier.txt"), "from an earlier commit");
    await GitAsync(repo, "reset", "--quiet");
    await GitAsync(repo, "add", "--", "earlier.txt");
    await GitAsync(repo, "commit", "-m", "Earlier pending commit");
    await GitAsync(repo, "remote", "set-url", "--push", "origin", Path.Combine(root, "missing.git"));
    await ExpectFailureAsync("Git push failed");
    Check((await GitAsync(repo, "status", "--porcelain")).Length == 0, "A failed push should retain the local commit.");
    Check((await GitAsync(remote, "show", "refs/heads/sync:work.txt")) == "first", "The failed push must not change the remote.");

    await GitAsync(repo, "remote", "set-url", "--push", "origin", remote);
    var retry = await sync.RunAsync(timeout.Token);
    Check(retry.Pushed, "A clean worktree should still retry a failed push.");
    Check(retry.Files is { Length: 2 } paths && paths.Contains("work.txt") && paths.Contains("remove.txt"),
        "Push details should list only the latest commit's paths, including deletions.");
    Check(await GitAsync(remote, "show", "refs/heads/sync:earlier.txt") == "from an earlier commit",
        "The retry should push earlier commits without listing their paths in the details.");
    Check((await GitAsync(remote, "show", "refs/heads/sync:work.txt")) == "second", "Retry should publish the local commit.");
    Check((await GitAsync(remote, "ls-tree", "refs/heads/sync", "remove.txt")).Length == 0,
        "Tracked deletions should be pushed.");
    Check((await GitAsync(repo, "rev-list", "--count", "HEAD")).Trim() == "3", "No empty commits should be created.");

    var followBranch = new GitSync(repo, "origin");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "follow sync");
    Check((await followBranch.RunAsync(timeout.Token)).Pushed, "An inferred branch should push to its matching remote branch.");
    await GitAsync(repo, "switch", "-c", "feature/another");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "follow another");
    Check((await followBranch.RunAsync(timeout.Token)).Pushed, "The same runner should follow a branch switch.");
    Check(await GitAsync(remote, "show", "refs/heads/feature/another:work.txt") == "follow another",
        "The new commit should reach the matching remote branch.");
    Check(await GitAsync(remote, "show", "refs/heads/sync:work.txt") == "follow sync",
        "Switching branches must not overwrite the previous remote branch.");

    await GitAsync(repo, "switch", "--detach");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "detached");
    await ExpectFailureAsync("Git symbolic-ref failed", followBranch);
    Check((await GitAsync(repo, "diff", "--cached", "--name-only")).Length == 0,
        "Detached-HEAD runs must not stage changes.");

    await GitAsync(repo, "restore", "--", "work.txt");
    await GitAsync(repo, "switch", "sync");
    File.WriteAllText(Path.Combine(repo, "keep.txt"), "eligible");
    const long oversizedBytes = 100L * 1024 * 1024 + 1;
    string trackedPath = Path.Combine(repo, "work.txt");
    using (FileStream tracked = File.Create(trackedPath))
        tracked.SetLength(oversizedBytes);
    var partial = await sync.RunAsync(timeout.Token);
    Check(partial.Pushed && partial.Warning?.Contains("work.txt", StringComparison.Ordinal) == true,
        "A tracked file exceeding 100 MiB must be reported without blocking eligible changes.");
    Check(partial.Files is ["keep.txt"], "Push details should exclude an oversized skipped path.");
    Check(await GitAsync(remote, "show", "refs/heads/sync:work.txt") == "follow sync" &&
        new FileInfo(trackedPath).Length == oversizedBytes,
        "The oversized tracked file must keep its previous committed version and its local edit.");
    Check(await GitAsync(remote, "show", "refs/heads/sync:keep.txt") == "eligible" &&
        (await GitAsync(repo, "diff", "--cached", "--name-only")).Length == 0,
        "Eligible files must be pushed and the oversized edit must not remain staged.");

    async Task ExpectFailureAsync(string expected, GitSync? runner = null)
    {
        try
        {
            await (runner ?? sync).RunAsync(timeout.Token);
        }
        catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException($"Expected sync to fail with: {expected}");
    }
}
finally
{
    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
        if (file.IsReadOnly)
            file.IsReadOnly = false;
    Directory.Delete(root, recursive: true);
}
Console.WriteLine("Git sync integration check passed.");

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
