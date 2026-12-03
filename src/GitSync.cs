using System.Diagnostics;

namespace GitAutoSync;

internal sealed class GitSync(string repository, string remote, string? branch = null)
{
    private readonly string _git = FindGit();

    internal async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        Task<string> GitAsync(params string[] args) => RunGitAsync(repository, cancellationToken, args);

        if ((await GitAsync("rev-parse", "--is-inside-work-tree", "--show-prefix")).TrimEnd() != "true")
            throw new InvalidOperationException("The target directory must be the root of a Git working tree.");

        string branchRef = (await GitAsync("symbolic-ref", "HEAD")).TrimEnd();
        if (!branchRef.StartsWith("refs/heads/", StringComparison.Ordinal))
            throw new InvalidOperationException($"HEAD does not point to a local branch: '{branchRef}'.");
        if (branch is not null && branchRef != $"refs/heads/{branch}")
            throw new InvalidOperationException($"Expected branch '{branch}', but found '{branchRef}'.");

        string operationPaths = await GitAsync("rev-parse", "--path-format=absolute",
            "--git-path", "MERGE_HEAD", "--git-path", "CHERRY_PICK_HEAD", "--git-path", "REVERT_HEAD",
            "--git-path", "rebase-merge", "--git-path", "rebase-apply", "--git-path", "sequencer",
            "--git-path", "BISECT_START");
        if (Lines(operationPaths).Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidOperationException("Finish or abort the in-progress Git operation before syncing.");

        string pushUrls = await GitAsync("remote", "get-url", "--push", "--all", "--", remote);
        if (Lines(pushUrls).Length != 1)
            throw new InvalidOperationException("The sync remote must have exactly one push URL.");

        await GitAsync("add", "--all", "--", ".");
        if ((await GitAsync("diff", "--cached", "--name-only", "-z", "--")).Length != 0)
            await GitAsync("commit", "-m", "Automatic sync");

        // Retry earlier commits even when this run did not create one.
        string pushOutput = await GitAsync("push", "--porcelain", "--no-follow-tags",
            "--recurse-submodules=no", "--", remote, $"{branchRef}:{branchRef}");
        return Lines(pushOutput).Any(line => line.Length > 1 && line[1] == '\t' && line[0] is ' ' or '*');
    }

    internal async Task<string> RunGitAsync(string directory, CancellationToken cancellationToken, params string[] args)
    {
        var startInfo = new ProcessStartInfo(_git)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string variable in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE" })
            startInfo.Environment.Remove(variable);
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";
        startInfo.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes -o StrictHostKeyChecking=yes";
        startInfo.Environment["GIT_SSH_VARIANT"] = "ssh";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("credential.interactive=false");
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);

        cancellationToken.ThrowIfCancellationRequested();
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Git.");
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(cancellationToken), output, error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // Git exited between the check and the kill.
                }
                await process.WaitForExitAsync();
            }
            throw;
        }

        string stdout = await output;
        if (process.ExitCode != 0)
        {
            string detail = (await error).Trim();
            if (detail.Length == 0)
                detail = stdout.Trim();
            throw new InvalidOperationException($"Git {args[0]} failed (exit {process.ExitCode}).\n{detail}");
        }
        return stdout;
    }

    private static string[] Lines(string output) =>
        output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

    private static string FindGit()
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = entry.Trim('"');
            if (Path.IsPathFullyQualified(directory))
            {
                string path = Path.Combine(directory, "git.exe");
                if (File.Exists(path))
                    return path;
            }
        }
        throw new FileNotFoundException("Git for Windows (git.exe) was not found on PATH.");
    }
}
