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
        // Upload statistics count a disc folder as part of its album.
        => ((SqliteConnection)connection).CreateFunction<string?, string?>("album_folder",
            folder => folder is null ? null : SearchResultProjector.AlbumFolder(folder), isDeterministic: true);
}
