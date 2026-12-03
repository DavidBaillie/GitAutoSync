using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GitAutoSync;

internal sealed class GitSync(string repository, string remote, string? branch = null)
{
    private const long GitFileLimit = 100 * 1024 * 1024;
    private const long LfsFileLimit = 1_000_000_000;
    private const string LfsVersion = "version https://git-lfs.github.com/spec/v1";
    private readonly string _git = FindGit();

    internal async Task<(bool Pushed, string? Warning, string[]? Files)> RunAsync(CancellationToken cancellationToken)
    {
        Task<string> GitAsync(params string[] args) =>
            RunGitAsync(repository, cancellationToken, args);

        // Make sure the target directory is at the root of the repository
        if ((await GitAsync("rev-parse", "--is-inside-work-tree", "--show-prefix")).TrimEnd() != "true")
            throw new InvalidOperationException("The target directory must be the root of a Git working tree.");

        // Read the current branch name and detect possible detached HEADs
        string branchRef = (await GitAsync("symbolic-ref", "HEAD")).TrimEnd();
        if (!branchRef.StartsWith("refs/heads/", StringComparison.Ordinal))
            throw new InvalidOperationException($"HEAD does not point to a local branch: '{branchRef}'.");
        if (branch is not null && branchRef != $"refs/heads/{branch}")
            throw new InvalidOperationException($"Expected branch '{branch}', but found '{branchRef}'.");

        // Check if another git operation is in progress, do not try to commit when this is happening
        string operationPaths = await GitAsync("rev-parse", "--path-format=absolute",
            "--git-path", "MERGE_HEAD", "--git-path", "CHERRY_PICK_HEAD", "--git-path", "REVERT_HEAD",
            "--git-path", "rebase-merge", "--git-path", "rebase-apply", "--git-path", "sequencer",
            "--git-path", "BISECT_START");
        if (Lines(operationPaths).Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidOperationException("Finish or abort the in-progress Git operation before syncing.");

        // Check the remote is configured
        string pushUrls = await GitAsync("remote", "get-url", "--push", "--all", "--", remote);
        if (Lines(pushUrls).Length != 1)
            throw new InvalidOperationException("The sync remote must have exactly one push URL.");

        // Add all the new changes to be tracked and create a commit
        await GitAsync("add", "--all", "--", ".");
        string? warning = await SkipLargeFilesAsync(cancellationToken);
        if ((await GitAsync("diff", "--cached", "--name-only", "-z", "--")).Length != 0)
            await GitAsync("commit", "-m", $"Automatic sync - {DateTime.Now:yyyy-MM-dd-HH-mm}");

        // Retry earlier commits even when this run did not create one.
        string pushOutput = await GitAsync("push", "--porcelain", "--no-follow-tags",
            "--recurse-submodules=no", "--", remote, $"{branchRef}:{branchRef}");
        bool pushed = Lines(pushOutput).Any(line => line.Length > 1 && line[1] == '\t' && line[0] is ' ' or '*');
        if (!pushed)
            return (false, warning, null);

        try
        {
            string paths = await GitAsync("log", "-1", "--format=", "--name-only", "--no-renames",
                "--diff-merges=first-parent", "-z", branchRef, "--");
            return (true, warning, paths.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (true, AddDetailsWarning("The file list took too long to load."), null);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            return (true, AddDetailsWarning(error.Message), null);
        }

        // A failure to read details cannot undo a successful push or replace a skipped-file warning.
        string AddDetailsWarning(string detail) =>
            $"{warning}{(warning is null ? "" : "\n\n")}Push succeeded, but its file list is unavailable. {detail}";
    }

    /// <summary>
    /// Unstages oversized files before an automatic commit without changing the working tree.
    /// </summary>
    /// <param name="cancellationToken">
    /// A <see cref="CancellationToken"/> to observe while waiting for the task to complete.
    /// </param>
    /// <returns>
    /// A warning listing skipped paths, their sizes, and their limits, or <see langword="null"/>
    /// if no files were skipped.
    /// </returns>
    /// <remarks>
    /// Runs after staging so the check sees what Git would commit. Regular files are checked
    /// against 100 MiB using the staged blob size; Git LFS pointers are checked against 1 GB
    /// using the payload size declared in the pointer.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A Git command fails or Git returns incomplete or invalid staged blob data.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// The operation was canceled.
    /// </exception>
    private async Task<string?> SkipLargeFilesAsync(CancellationToken cancellationToken)
    {
        // Inspect staged additions, modifications, and type changes. Deletions have no new blob.
        string diff = await RunGitAsync(repository, cancellationToken, "diff", "--cached", "--raw",
            "--no-abbrev", "--no-renames", "--diff-filter=AMT", "-z", "--");

        // Disabling rename detection gives one path per header; NUL separators preserve unusual filenames.
        string[] fields = diff.Split('\0');
        var files = new List<(string Path, string Oid)>();
        for (int i = 0; i < fields.Length - 1; i += 2)
        {
            string[] header = fields[i].Split(' ');
            // Mode 160000 is a submodule commit reference, not a file blob.
            if (header[1] != "160000")
                files.Add((fields[i + 1], header[3]));
        }
        if (files.Count == 0)
            return null;

        // Query each unique blob's size in one Git process without reading its contents.
        string[] oids = [.. files.Select(file => file.Oid).Distinct()];
        string[] metadata = Lines(await RunGitWithInputAsync(repository, cancellationToken,
            string.Join('\n', oids) + "\n", Encoding.UTF8, "cat-file", "--batch-check"));
        var sizes = new Dictionary<string, long>();

        foreach (string line in metadata)
        {
            string[] parts = line.Split(' ');
            if (parts.Length != 3 || parts[1] != "blob" ||
                !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                throw new InvalidOperationException($"Could not read the staged Git blob size: {line}");
            sizes.Add(parts[0], size);
        }

        if (oids.Any(oid => !sizes.ContainsKey(oid)))
            throw new InvalidOperationException("Git did not return sizes for all staged blobs.");

        // Read only blobs in the pointer size range; the pointer's size field describes the LFS upload.
        string[] candidates = [.. oids.Where(oid => sizes[oid] is >= 100 and < 1024)];
        var lfsSizes = new Dictionary<string, long>();
        if (candidates.Length != 0)
        {
            // Latin-1 keeps byte offsets intact even when a small, non-pointer blob is binary.
            string blobs = await RunGitWithInputAsync(repository, cancellationToken,
                string.Join('\n', candidates) + "\n", Encoding.Latin1, "cat-file", "--batch");
            int offset = 0;
            foreach (string oid in candidates)
            {
                // Batch output contains a header, exactly the declared number of bytes, then a newline.
                string header = FormattableString.Invariant($"{oid} blob {sizes[oid]}\n");
                int length = (int)sizes[oid];
                if (!blobs.AsSpan(offset).StartsWith(header, StringComparison.Ordinal) ||
                    offset + header.Length + length >= blobs.Length ||
                    blobs[offset + header.Length + length] != '\n')
                    throw new InvalidOperationException($"Could not read staged Git blob {oid}.");

                offset += header.Length;
                string[] pointer = Lines(blobs.Substring(offset, length));
                offset += length + 1;
                if (pointer.Length >= 3 && pointer[0] == LfsVersion &&
                    pointer[^2].StartsWith("oid sha256:", StringComparison.Ordinal) &&
                    pointer[^2].Length == 75 && pointer[^2][11..].All(Uri.IsHexDigit) &&
                    pointer[^1].StartsWith("size ", StringComparison.Ordinal) &&
                    long.TryParse(pointer[^1].AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out long lfsSize))
                    lfsSizes.Add(oid, lfsSize);
            }
        }

        // Apply the limit for each storage type and collect literal paths and user-facing details.
        var skipped = new List<string>();
        var details = new List<string>();
        foreach (var (path, oid) in files)
        {
            bool isLfs = lfsSizes.TryGetValue(oid, out long size);
            if (!isLfs)
                size = sizes[oid];
            long limit = isLfs ? LfsFileLimit : GitFileLimit;
            if (size <= limit)
                continue;
            skipped.Add($":(top,literal){path}");
            details.Add($"{path}: {size:N0} bytes (limit: {limit:N0} bytes)");
        }
        if (skipped.Count == 0)
            return null;

        // Reset only the skipped index entries to HEAD, leaving the working tree and other staged changes intact.
        await RunGitWithInputAsync(repository, cancellationToken, string.Join('\0', skipped) + "\0", Encoding.UTF8,
            "reset", "--quiet", "--pathspec-from-file=-", "--pathspec-file-nul");
        return "Skipped oversized files. Move, shrink, or ignore them, or use Git LFS for regular files within the LFS limit.\n\n"
            + string.Join('\n', details);
    }

    internal Task<string> RunGitAsync(string directory, CancellationToken cancellationToken, params string[] args) =>
        RunGitWithInputAsync(directory, cancellationToken, null, Encoding.UTF8, args);

    private async Task<string> RunGitWithInputAsync(string directory, CancellationToken cancellationToken,
        string? input, Encoding outputEncoding, params string[] args)
    {
        var startInfo = new ProcessStartInfo(_git)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = outputEncoding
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
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await Task.WhenAll(process.WaitForExitAsync(cancellationToken), output, error, WriteInputAsync());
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

        async Task WriteInputAsync()
        {
            using var stdin = process.StandardInput;
            if (input is not null)
                await stdin.WriteAsync(input.AsMemory(), cancellationToken);
        }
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
