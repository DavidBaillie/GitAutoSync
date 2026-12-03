namespace GitAutoSync;

internal sealed record SyncStatus(
    DateTimeOffset? LastPush = null,
    string? LastError = null,
    bool Paused = false,
    string[]? LastPushFiles = null);
