using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sockseek.Core.Services;

namespace Sockseek.Persistence.Sqlite;

/// <summary>Functions the database's own queries call, registered on every connection a context opens.</summary>
internal sealed class SqliteFunctions : DbConnectionInterceptor
{
    public static readonly SqliteFunctions Instance = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        => Register(connection);

    public override Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Register(connection);
        return Task.CompletedTask;
    }

    private static void Register(DbConnection connection)
    {
        var sqlite = (SqliteConnection)connection;
        // Upload statistics count a disc folder as part of its album.
        sqlite.CreateFunction<string?, string?>("album_folder",
            folder => folder is null ? null : SearchResultProjector.AlbumFolder(folder), isDeterministic: true);
        // Text filters compare text that is not plain ASCII the way the rest of the daemon does.
        sqlite.CreateFunction<string?, string, bool>("contains_display_text",
            (value, filter) => value is not null && Sockseek.Core.Utils.ContainsDisplayText(value, filter), isDeterministic: true);
    }
}
