using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

internal static class OutputStaging
{
    public const string IncompleteExtension = ".incomplete";
    public const string DirectoryName = ".sockseek-staging";

    public static string Root(OutputSettings output)
    {
        var parentDir = string.IsNullOrWhiteSpace(output.ParentDir)
            ? Directory.GetCurrentDirectory()
            : output.ParentDir;
        return Path.Join(parentDir, DirectoryName);
    }

    public static string PathOf(OutputSettings output, params ReadOnlySpan<string?> parts)
        => Utils.RequireBelow(Path.Join([Root(output), .. parts]), Root(output));

    public static bool Contains(string? path, OutputSettings output)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            return Utils.IsBelow(path, Root(output));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
