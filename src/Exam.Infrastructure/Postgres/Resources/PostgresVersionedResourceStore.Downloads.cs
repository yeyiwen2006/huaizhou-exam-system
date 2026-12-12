using Npgsql;

namespace Exam.Infrastructure.Postgres.Resources;

public sealed record EncryptedPackageDownload(string ResourceId, long Version, ReadOnlyMemory<byte> EncryptedContent);

public sealed partial class PostgresVersionedResourceStore
{
    private const string PreparedResourceAccess = """
        JOIN authorized_preparations AS preparation ON preparation.preparation_id = @preparation
        WHERE resource.resource_id = @resource AND preparation.session_id = @session
          AND preparation.device_id = @device AND resource.exam_id = preparation.exam_id
          AND resource.resource_kind = 'paper-package' AND resource.resource_version = preparation.paper_version;
        """;
    private const string DownloadColumns = """
        SELECT resource.resource_id, resource.resource_version, revision.revision,
               CASE WHEN revision.revision = @cached_revision THEN NULL ELSE resource.encrypted_content END
        FROM exam.versioned_resources resource CROSS JOIN exam.confirmation_resource_revision revision

        """;
    private sealed class CachedPackage(long revision, byte[] bytes, long lastUse)
    {
        public long Revision { get; } = revision;
        public byte[] Bytes { get; } = bytes;
        public long LastUse { get; set; } = lastUse;
    }

    // Only ciphertext is shared. Every request re-evaluates authorization, the visible
    // resource row and the publication revision together in one PostgreSQL snapshot.
    private const long MaxCachedBytes = 128L * 1024 * 1024;
    private readonly object _downloadGate = new();
    private readonly SemaphoreSlim _coldDownload = new(1, 1);
    private readonly Dictionary<string, CachedPackage> _downloads = new(StringComparer.Ordinal);
    private long _cachedBytes;
    private long _useOrder;

    public async Task<EncryptedPackageDownload?> DownloadForPreparationAsync(
        string resourceId, string preparationId, string sessionId, string deviceId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            PreparedEntryAccessSql.CurrentPreparationsCte + DownloadColumns + PreparedResourceAccess);
        AddPreparationParameters(command, resourceId, preparationId, sessionId, deviceId);
        return await ReadDownloadAsync(command, resourceId, cancellationToken);
    }

    public async Task<EncryptedPackageDownload?> DownloadForPaperAsync(
        string resourceId, string examId, long paperVersion, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(DownloadColumns + """
            WHERE resource.resource_id = @resource AND resource.exam_id = @exam
              AND resource.resource_kind = 'paper-package' AND resource.resource_version = @version;
            """);
        command.Parameters.AddWithValue("resource", resourceId);
        command.Parameters.AddWithValue("exam", examId);
        command.Parameters.AddWithValue("version", paperVersion);
        return await ReadDownloadAsync(command, resourceId, cancellationToken);
    }

    private static void AddPreparationParameters(NpgsqlCommand command, string resourceId, string preparationId,
        string sessionId, string deviceId)
    {
        command.Parameters.AddWithValue("resource", resourceId);
        command.Parameters.AddWithValue("preparation", preparationId);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("device", deviceId);
    }

    private async Task<EncryptedPackageDownload?> ReadDownloadAsync(
        NpgsqlCommand command, string resourceId, CancellationToken cancellationToken)
    {
        var cached = Lookup();
        if (cached is not null) return await ReadAuthorizedAsync(command, resourceId, cached, cancellationToken);

        // A room can request the same large ciphertext simultaneously. Wait before
        // renting a connection and still check each student's own authorization.
        await _coldDownload.WaitAsync(cancellationToken);
        try { return await ReadAuthorizedAsync(command, resourceId, Lookup(), cancellationToken); }
        finally { _coldDownload.Release(); }

        CachedPackage? Lookup()
        {
            lock (_downloadGate)
            {
                if (!_downloads.TryGetValue(resourceId, out var entry)) return null;
                entry.LastUse = ++_useOrder;
                return entry;
            }
        }
    }

    private async Task<EncryptedPackageDownload?> ReadAuthorizedAsync(
        NpgsqlCommand command, string resourceId, CachedPackage? cached, CancellationToken cancellationToken)
    {
        command.Parameters.AddWithValue("cached_revision", cached?.Revision ?? -1L);
        // Sequential access avoids buffering the entire row in addition to the output array.
        await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var version = reader.GetInt64(1);
        var revision = reader.GetInt64(2);
        var bytes = await reader.IsDBNullAsync(3, cancellationToken) ? cached!.Bytes :
            Remember(resourceId, revision, await reader.GetFieldValueAsync<byte[]>(3, cancellationToken));
        return new(resourceId, version, bytes);
    }

    private byte[] Remember(string resourceId, long revision, byte[] bytes)
    {
        if (bytes.LongLength > MaxCachedBytes) return bytes;
        lock (_downloadGate)
        {
            if (_downloads.TryGetValue(resourceId, out var existing))
            {
                if (existing.Revision == revision) return existing.Bytes;
                if (existing.Revision > revision) return bytes;
                _downloads.Remove(resourceId);
                _cachedBytes -= existing.Bytes.LongLength;
            }
            while (_downloads.Count >= 8 || _cachedBytes + bytes.LongLength > MaxCachedBytes)
            {
                var oldest = _downloads.MinBy(pair => pair.Value.LastUse);
                _downloads.Remove(oldest.Key);
                _cachedBytes -= oldest.Value.Bytes.LongLength;
            }
            _downloads.Add(resourceId, new CachedPackage(revision, bytes, ++_useOrder));
            _cachedBytes += bytes.LongLength;
            return bytes;
        }
    }
}
