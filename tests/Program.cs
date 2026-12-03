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

    Check(await sync.RunAsync(timeout.Token), "An initial commit should create the remote branch.");
    Check((await GitAsync(remote, "show", "refs/heads/sync:work.txt")) == "first", "New files should be pushed.");
    Check(!(await GitAsync(remote, "ls-tree", "-r", "--name-only", "refs/heads/sync")).Contains("private.txt"),
        "Ignored files must not be pushed.");
    Check(!await sync.RunAsync(timeout.Token), "An up-to-date push should not update the last-push time.");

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
    await GitAsync(repo, "remote", "set-url", "--push", "origin", Path.Combine(root, "missing.git"));
    await ExpectFailureAsync("Git push failed");
    Check((await GitAsync(repo, "status", "--porcelain")).Length == 0, "A failed push should retain the local commit.");
    Check((await GitAsync(remote, "show", "refs/heads/sync:work.txt")) == "first", "The failed push must not change the remote.");

    await GitAsync(repo, "remote", "set-url", "--push", "origin", remote);
    Check(await sync.RunAsync(timeout.Token), "A clean worktree should still retry a failed push.");
    Check((await GitAsync(remote, "show", "refs/heads/sync:work.txt")) == "second", "Retry should publish the local commit.");
    Check((await GitAsync(remote, "ls-tree", "refs/heads/sync", "remove.txt")).Length == 0,
        "Tracked deletions should be pushed.");
    Check((await GitAsync(repo, "rev-list", "--count", "HEAD")).Trim() == "2", "No empty commits should be created.");

    var followBranch = new GitSync(repo, "origin");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "follow sync");
    Check(await followBranch.RunAsync(timeout.Token), "An inferred branch should push to its matching remote branch.");
    await GitAsync(repo, "switch", "-c", "feature/another");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "follow another");
    Check(await followBranch.RunAsync(timeout.Token), "The same runner should follow a branch switch.");
    Check(await GitAsync(remote, "show", "refs/heads/feature/another:work.txt") == "follow another",
        "The new commit should reach the matching remote branch.");
    Check(await GitAsync(remote, "show", "refs/heads/sync:work.txt") == "follow sync",
        "Switching branches must not overwrite the previous remote branch.");

    await GitAsync(repo, "switch", "--detach");
    File.WriteAllText(Path.Combine(repo, "work.txt"), "detached");
    await ExpectFailureAsync("Git symbolic-ref failed", followBranch);
    Check((await GitAsync(repo, "diff", "--cached", "--name-only")).Length == 0,
        "Detached-HEAD runs must not stage changes.");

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
