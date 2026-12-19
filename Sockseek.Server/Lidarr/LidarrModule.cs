namespace Sockseek.Server.Lidarr;

/// <summary>
/// Everything the server has to know of the Lidarr integration. It is built on what any feature uses: jobs,
/// result views, the wishlists' search turns (<see cref="Wishlists.IScheduledSearches"/>) and the integrations' state.
/// </summary>
internal static class LidarrModule
{
    public const string Name = "Lidarr";

    /// <summary>Before the engine is added, which would otherwise resume an interrupted download's files by themselves.</summary>
    public static void AddLidarr(this IServiceCollection services)
    {
        services.AddSingleton<LidarrConnection>();
        services.AddHostedService(sp => sp.GetRequiredService<LidarrConnection>());
        services.AddSingleton<LidarrSearches>();
        services.AddSingleton<Wishlists.IScheduledSearches>(sp => sp.GetRequiredService<LidarrSearches>());
        services.AddSingleton<LidarrImports>();
        services.AddSingleton<LidarrDownloads>();
        services.AddHostedService(sp => sp.GetRequiredService<LidarrDownloads>());
    }
}
