using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;
using TrackStash.Core.Normalization;
using TrackStash.Core.Storage;

namespace TrackStash.Core.Sqlite;

internal sealed partial class SqliteLabelRepository
{
    public async ValueTask<LabelReferenceAcceptanceResult> RemoveSonoVaultAsync(string labelId, string expectedVersion,
        string candidateId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        await RejectRetiredAsync(labelId, cancellationToken).ConfigureAwait(false);
        var label = await GetByIdAsync(labelId, cancellationToken).ConfigureAwait(false);
        if (label is null) return new(LabelReferenceAcceptanceStatus.NotFound);
        if (label.Version != expectedVersion) return new(LabelReferenceAcceptanceStatus.Stale);
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = """
            DELETE FROM label_external_ref WHERE label_id=@id AND source='sonovault' AND external_id=@external;
            """;
        command.Parameters.AddWithValue("@id", labelId);
        command.Parameters.AddWithValue("@external", candidateId);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            return new(LabelReferenceAcceptanceStatus.ReferenceNotFound);
        command.CommandText = """
            INSERT INTO label_observation(observation_id,label_id,original_label_id,field_name,value_json,source,
                external_id,retrieved_utc,decision,reviewed_utc,reviewed_by)
            VALUES(@observation,@id,@id,'identity',@value,'sonovault',@external,@reviewed,'rejected',@reviewed,'catalog operator');
            """;
        command.Parameters.AddWithValue("@observation", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("@value", JsonSerializer.Serialize(new { Id = candidateId, Action = "removed" }));
        command.Parameters.AddWithValue("@reviewed", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return new(LabelReferenceAcceptanceStatus.Accepted, await GetByIdAsync(labelId, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<LabelReferenceAcceptanceResult> AcceptSonoVaultAsync(string labelId, string expectedVersion,
        string candidateId, string candidateName, DateTimeOffset retrievedAt, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(candidateId, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 ||
            candidateId != number.ToString(CultureInfo.InvariantCulture) || string.IsNullOrWhiteSpace(candidateName))
            throw new ArgumentException("A valid SonoVault identity and name are required.");
        await RejectRetiredAsync(labelId, cancellationToken).ConfigureAwait(false);
        var label = await GetByIdAsync(labelId, cancellationToken).ConfigureAwait(false);
        if (label is null) return new(LabelReferenceAcceptanceStatus.NotFound);
        if (label.Version != expectedVersion) return new(LabelReferenceAcceptanceStatus.Stale);
        if (EntityNameNormalizer.NormalizeStrict(label.Name) == EntityNameNormalizer.NormalizeStrict("Not on Label"))
            return new(LabelReferenceAcceptanceStatus.Placeholder);
        using var owners = _connection.CreateCommand();
        owners.Transaction = _transaction;
        owners.CommandText = """
            SELECT label_id,external_id FROM label_external_ref WHERE source='sonovault'
            """;
        await using var reader = await owners.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var already = false;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var owner = reader.GetString(0);
            var id = reader.GetString(1);
            var same = long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var existing) && existing == number;
            if (owner != labelId && same)
                return new(LabelReferenceAcceptanceStatus.Conflict);
            if (owner == labelId && same) already = true;
        }
        await reader.DisposeAsync().ConfigureAwait(false);
        if (already) return new(LabelReferenceAcceptanceStatus.AlreadyAccepted, label);
        var observationId = Guid.NewGuid().ToString("N");
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = """
            INSERT INTO label_external_ref(label_id,source,external_id,is_primary,last_seen_utc,payload_json)
            VALUES(@id,'sonovault',@external,0,@retrieved,@payload);
            INSERT INTO label_observation(observation_id,label_id,original_label_id,field_name,value_json,source,
                external_id,retrieved_utc,decision,reviewed_utc,reviewed_by)
            VALUES(@observation,@id,@id,'identity',@value,'sonovault',@external,@retrieved,'accepted',@reviewed,'catalog operator');
            """;
        command.Parameters.AddWithValue("@id", labelId);
        command.Parameters.AddWithValue("@external", candidateId);
        command.Parameters.AddWithValue("@retrieved", retrievedAt.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@reviewed", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@observation", observationId);
        command.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(new { ObservationId = observationId }));
        command.Parameters.AddWithValue("@value", JsonSerializer.Serialize(new { Id = candidateId, Name = candidateName }));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return new(LabelReferenceAcceptanceStatus.Accepted, await GetByIdAsync(labelId, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<LabelPage> QueryAsync(LabelQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        _connection.CreateFunction<string?, string>("trackstash_normalize", EntityNameNormalizer.NormalizeStrict, isDeterministic: true);
        const string source = """
            WITH linked AS (
              SELECT DISTINCT m.recording_id FROM media_file_recording_match m
              JOIN media_file f ON f.media_file_id=m.media_file_id WHERE m.override_state IN (1,3)
            ),
            label_recordings AS (
              SELECT DISTINCT ll.label_id,p.recording_id FROM release_label_link ll
              JOIN release_recording p ON p.release_id=ll.release_id
            ),
            coverage AS (
              SELECT lr.label_id,count(*) AS total,count(linked.recording_id) AS covered
              FROM label_recordings lr LEFT JOIN linked ON linked.recording_id=lr.recording_id GROUP BY lr.label_id
            )
            """;
        const string filter = """
            WHERE (@search IS NULL OR instr(trackstash_normalize(l.name), @search) > 0
                OR EXISTS (SELECT 1 FROM label_alias a WHERE a.label_id = l.label_id
                    AND instr(trackstash_normalize(a.value), @search) > 0))
              AND (@normalizedName IS NULL OR l.normalized_name = @normalizedName)
              AND (@source IS NULL OR EXISTS (SELECT 1 FROM label_external_ref r
                    WHERE r.label_id = l.label_id AND r.source = @source
                      AND (@externalId IS NULL OR r.external_id = @externalId)))
              AND (@sonovault IS NULL OR
                   (@sonovault = 'linked') = EXISTS (SELECT 1 FROM label_external_ref r
                     WHERE r.label_id = l.label_id AND r.source = 'sonovault'))
              AND (@media IS NULL
                OR (@media='no-tracks' AND coalesce(v.total,0)=0)
                OR (@media='none' AND v.total>0 AND v.covered=0)
                OR (@media='partial' AND v.covered>0 AND v.covered<v.total)
                OR (@media='complete' AND v.total>0 AND v.covered=v.total))
            """;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.Parameters.AddWithValue("@search", query.Search is null ? DBNull.Value : EntityNameNormalizer.NormalizeStrict(query.Search));
        cmd.Parameters.AddWithValue("@normalizedName", (object?)query.NormalizedName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@source", (object?)query.Source ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@externalId", (object?)query.ExternalId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@media", (object?)query.Media ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sonovault", (object?)query.SonoVault ?? DBNull.Value);
        cmd.CommandText = source + $" SELECT COUNT(*) FROM label l LEFT JOIN coverage v ON v.label_id=l.label_id {filter}";
        var total = checked((int)(long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!);
        var column = query.SortBy switch
        {
            LabelSortField.Name => "l.name",
            LabelSortField.SortName => "l.sort_name",
            LabelSortField.Id => "l.label_id",
            LabelSortField.Missing => "(coalesce(v.total,0)-coalesce(v.covered,0))",
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };
        var direction = query.Descending ? "DESC" : "ASC";
        cmd.CommandText = source + $"""
            SELECT l.label_id, l.name, l.sort_name, l.version,coalesce(v.total,0),coalesce(v.covered,0)
            FROM label l LEFT JOIN coverage v ON v.label_id=l.label_id
            {filter}
            ORDER BY {column} {direction}, l.label_id ASC
            LIMIT @limit OFFSET @offset
            """;
        cmd.Parameters.AddWithValue("@limit", query.PageSize);
        cmd.Parameters.AddWithValue("@offset", ((long)query.Page - 1) * query.PageSize);
        var items = new List<LabelListItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            items.Add(new LabelListItem(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5)));
        return new LabelPage(items, total, query.Page, query.PageSize);
    }

    public async ValueTask<LabelUpdateResult> UpdateAsync(string labelId, string expectedVersion, LabelUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(labelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersion);
        ArgumentNullException.ThrowIfNull(update);
        update.Validate();
        await RejectRetiredAsync(labelId, cancellationToken).ConfigureAwait(false);
        var before = update.SetProfile ? await ReadProfileAsync(labelId, cancellationToken).ConfigureAwait(false) : null;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = """
            UPDATE label SET
                name = CASE WHEN @setName THEN @name ELSE name END,
                normalized_name = CASE WHEN @setName THEN @normalizedName ELSE normalized_name END,
                sort_name = CASE WHEN @setSortName THEN @sortName ELSE sort_name END,
                updated_utc = @updated
            WHERE label_id = @id AND version = @version
            """;
        cmd.Parameters.AddWithValue("@id", labelId);
        cmd.Parameters.AddWithValue("@version", expectedVersion);
        cmd.Parameters.AddWithValue("@setName", update.SetName);
        cmd.Parameters.AddWithValue("@name", (object?)update.Name?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@normalizedName", EntityNameNormalizer.NormalizeStrict(update.Name));
        cmd.Parameters.AddWithValue("@setSortName", update.SetSortName);
        cmd.Parameters.AddWithValue("@sortName", (object?)update.SortName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToString("O"));
        using var savepoint = _connection.CreateCommand();
        savepoint.Transaction = _transaction;
        savepoint.CommandText = "SAVEPOINT label_update";
        await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (affected == 1 && update.SetProfile)
            {
                await WriteProfileAsync(labelId, update.Profile!, cancellationToken).ConfigureAwait(false);
                await RecordProfileRevisionAsync(labelId, before!, update.Profile!, cancellationToken).ConfigureAwait(false);
            }
            var label = await GetByIdAsync(labelId, cancellationToken).ConfigureAwait(false);
            savepoint.CommandText = "RELEASE label_update";
            await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return affected == 1
                ? new LabelUpdateResult(LabelUpdateStatus.Updated, label)
                : new LabelUpdateResult(label is null ? LabelUpdateStatus.NotFound : LabelUpdateStatus.Stale);
        }
        catch
        {
            savepoint.CommandText = "ROLLBACK TO label_update; RELEASE label_update";
            await savepoint.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
