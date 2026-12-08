using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261208120000_NonAudioSongsAreRemoteFiles")]
public sealed class NonAudioSongsAreRemoteFiles : Migration
{
    // A song is an audio file. Earlier rows stored other files as songs: an
    // album's cover art, booklets and logs, and files hand-picked from a music
    // search, each with a query made up from the filename. They become remote
    // files of the same peer file, named by the file's own name like a remote file is.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        UPDATE jobs SET
            kind = 'RemoteFile',
            item_name = other.leaf,
            query_text = other.leaf,
            payload_json = json_object(
                'Target', json(other.target),
                'OutputPath', json_object('Components', json_array(other.leaf)),
                'File', json(json_extract(jobs.payload_json, '$.File')))
        FROM (
            SELECT id, target, leaf,
                CASE WHEN instr(leaf, '.') > 0
                    THEN lower(substr(leaf, length(rtrim(leaf, replace(leaf, '.', '')))))
                    ELSE '' END AS extension
            FROM (
                SELECT id, target, replace(path, rtrim(path, replace(path, '\', '')), '') AS leaf
                FROM (
                    SELECT song.id,
                        rtrim(replace(coalesce(
                            json_extract(song.payload_json, '$.ExactTarget.Identity.Filename'),
                            json_extract(song.payload_json, '$.ResolvedTarget.Filename')), '/', '\'), '\') AS path,
                        CASE WHEN json_type(song.payload_json, '$.ExactTarget') = 'object'
                            THEN json_extract(song.payload_json, '$.ExactTarget')
                            ELSE json_object(
                                'Identity', json_object(
                                    'Username', json_extract(song.payload_json, '$.ResolvedTarget.Username'),
                                    'Filename', json_extract(song.payload_json, '$.ResolvedTarget.Filename')),
                                'Size', json_extract(song.payload_json, '$.ResolvedTarget.Size'),
                                'Extension', json_extract(song.payload_json, '$.ResolvedTarget.Extension'),
                                'BitRate', json_extract(song.payload_json, '$.ResolvedTarget.BitRate'),
                                'BitDepth', json_extract(song.payload_json, '$.ResolvedTarget.BitDepth'),
                                'SampleRate', json_extract(song.payload_json, '$.ResolvedTarget.SampleRate'),
                                'Length', json_extract(song.payload_json, '$.ResolvedTarget.Length'),
                                'Attributes', json(json_extract(song.payload_json, '$.ResolvedTarget.Attributes')))
                            END AS target
                    FROM jobs song
                    WHERE song.kind = 'Song')
                WHERE path IS NOT NULL)
        ) other
        WHERE jobs.id = other.id AND other.leaf <> ''
            AND other.extension NOT IN ('.mp3', '.flac', '.ogg', '.m4a', '.m4b', '.opus', '.wav', '.aac', '.alac',
                '.aif', '.aiff', '.ape', '.wv', '.wma', '.dsf', '.mka', '.mpc');
        """);

    protected override void Down(MigrationBuilder migration) { }
}
