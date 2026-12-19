using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Quaymaster.Application.Abstractions;
using Quaymaster.Domain.Auditing;
using Quaymaster.Domain.Redaction;

namespace Quaymaster.Application.Audit;

/// <summary>
/// Default <see cref="IAuditLog"/>: serialises the parameters, redacts them (whole-object walk plus known-value
/// scrubbing, exactly like every other outbound path), stamps the time and appends through <see cref="IAuditRepository"/>.
/// There is deliberately no update or delete path besides the retention prune.
/// <para>
/// <paramref name="host"/> (set for every host except the default one): audit_log has no host column, so the host name
/// is stamped into the parameters as <c>"dockerHost"</c>, making a mutation on a remote daemon attributable to that daemon.
/// </para>
/// </summary>
public sealed class AuditLog(IAuditRepository repository, TimeProvider time, int retentionDays, Scrubber? scrubber = null, string? host = null) : IAuditLog
{
    private static readonly JsonSerializerOptions ParamOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Task RecordAsync(AuditRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        string? paramsJson = null;
        if (record.Params is not null || host is not null)
        {
            var redacted = record.Params is null ? null : Redactor.RedactDeep(JsonSerializer.SerializeToNode(record.Params, ParamOptions));
            if (host is not null)
            {
                redacted = StampHost(redacted, host);
            }

            paramsJson = redacted?.ToJsonString(ParamOptions);
            if (paramsJson is not null && scrubber is not null)
            {
                paramsJson = scrubber.Scrub(paramsJson);
            }
        }

        var entry = new AuditEntry(
            time.GetUtcNow(),
            record.Actor,
            record.Ip,
            record.Action,
            record.Target,
            paramsJson,
            record.Outcome,
            record.DurationMs);
        return repository.AddAsync(entry, ct);
    }

    public Task<int> PruneAsync(CancellationToken ct = default) =>
        repository.PruneAsync(time.GetUtcNow().AddDays(-retentionDays), ct);

    /// <summary>Adds <c>"dockerHost"</c> to an object; wraps any other shape as <c>{ dockerHost, params }</c>.</summary>
    private static JsonObject StampHost(JsonNode? node, string host)
    {
        switch (node)
        {
            case null:
                return new JsonObject { ["dockerHost"] = host };
            case JsonObject obj:
                obj["dockerHost"] = host;
                return obj;
            default:
                return new JsonObject { ["dockerHost"] = host, ["params"] = node };
        }
    }
}
