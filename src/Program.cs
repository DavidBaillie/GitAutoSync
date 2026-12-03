using System.Security.Cryptography;
using System.Text;

namespace GitAutoSync;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Initialize WinForms UI
        ApplicationConfiguration.Initialize();

        // Check input args for being correct
        if (args.Length is not (2 or 3) || args.Any(string.IsNullOrWhiteSpace) || !Path.IsPathFullyQualified(args[0]))
        {
            MessageBox.Show("Usage: GitAutoSync.exe <absolute-repo-path> <remote> [branch]", "Git Auto Sync");
            return;
        }

        try
        {
            // Grab the name of the repo so we can make sure only 1 runtime syncs it
            string repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));
            string repoId = Hash(repository.ToUpperInvariant());

            // System wide mutex to prevent other runtimes from duplicating this work.
            // Released when runtime stops.
            using var instance = new Mutex(initiallyOwned: true, $@"Local\GitAutoSync-{repoId}", out bool created);
            if (!created)
                return;

            // Setup the sync handler 
            string? branch = args.Length == 3 ? args[2] : null;
            var sync = new GitSync(repository, args[1], branch);

            // Grab the local app data folder for us to save contents to for the user
            string statePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GitAutoSync", $"{Hash($"{repoId}\n{args[1]}\n{branch}")}.json");

            // Start the app tray so the user has some form of GUI to work with
            using var tray = new TrayContext(sync, statePath);
            Application.Run(tray);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(error.Message, "Git Auto Sync", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
