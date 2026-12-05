namespace MaxBackup.Shared;

public static class SmbPath
{
    // Reject device namespaces, empty components, and components that Windows would normalize.
    public static bool TryGetShareRoot(string? path, out string shareRoot)
    {
        shareRoot = string.Empty;
        if (path == null || !path.StartsWith(@"\\", StringComparison.Ordinal))
            return false;

        var parts = path[2..].TrimEnd('\\').Split('\\');
        if (parts.Length < 2 || parts.Any(IsInvalidComponent))
            return false;

        shareRoot = $@"\\{parts[0]}\{parts[1]}";
        return true;
    }

    public static bool IsWithinShare(string? destination, string shareRoot) =>
        TryGetShareRoot(destination, out var destinationRoot) &&
        string.Equals(destinationRoot, shareRoot, StringComparison.OrdinalIgnoreCase);

    private static bool IsInvalidComponent(string part) =>
        part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
        part.Any(character => character < ' ' || "<>:\"/|?*".Contains(character));
}
