using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Quaymaster.Application.Abstractions;

namespace Quaymaster.Infrastructure.Persistence.Repositories;

/// <summary><c>host_configs</c>: the registered Docker hosts. The database is the source of truth once seeded.</summary>
internal sealed class HostConfigStore(IDbContextFactory<AppDbContext> factory) : IHostConfigStore
{
    private const string Select =
        "SELECT id AS Id, name AS Name, endpoint AS Endpoint, safety_read_only AS SafetyReadOnly, safety_managed_scope AS SafetyManagedScope, " +
        "safety_visible_scope AS SafetyVisibleScope, safety_protected_names AS SafetyProtectedNames, safety_self_container AS SafetySelfContainer, " +
        "created_at AS CreatedAt FROM host_configs ORDER BY id";

    public IReadOnlyList<StoredHost> LoadOrSeed(IReadOnlyList<StoredHost> seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        using var db = factory.CreateDbContext();
        using var tx = db.Database.BeginTransaction();
        var rows = db.Database.SqlQueryRaw<HostConfigEntity>(Select).ToList();
        if (rows.Count == 0 && seed.Count > 0)
        {
            foreach (var host in seed)
            {
                Insert(db, host);
            }

            rows = db.Database.SqlQueryRaw<HostConfigEntity>(Select).ToList();
        }

        tx.Commit();
        return [.. rows.Select(ToStored)];
    }

    public async Task<bool> TryAddAsync(StoredHost host, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(host);
        await using var db = await factory.CreateDbContextAsync(ct);
        var (readOnly, managed, visible, protectedNames, self, createdAt) = Columns(host);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO host_configs (name, endpoint, safety_read_only, safety_managed_scope, safety_visible_scope, safety_protected_names, safety_self_container, created_at) VALUES ({host.Name}, {host.Endpoint}, {readOnly}, {managed}, {visible}, {protectedNames}, {self}, {createdAt}) ON CONFLICT(name) DO NOTHING",
            ct);
        return inserted == 1;
    }

    private static void Insert(AppDbContext db, StoredHost host)
    {
        var (readOnly, managed, visible, protectedNames, self, createdAt) = Columns(host);
        db.Database.ExecuteSqlInterpolated(
            $"INSERT INTO host_configs (name, endpoint, safety_read_only, safety_managed_scope, safety_visible_scope, safety_protected_names, safety_self_container, created_at) VALUES ({host.Name}, {host.Endpoint}, {readOnly}, {managed}, {visible}, {protectedNames}, {self}, {createdAt}) ON CONFLICT(name) DO NOTHING");
    }

    private static (long? ReadOnly, string? Managed, string? Visible, string? Protected, string? Self, long CreatedAt) Columns(StoredHost host) => (
        host.Safety.ReadOnly is { } ro ? (ro ? 1 : 0) : null,
        ToJson(host.Safety.ManagedScope),
        ToJson(host.Safety.VisibleScope),
        ToJson(host.Safety.ProtectedNames),
        host.Safety.SelfContainer,
        host.CreatedAt.ToUnixTimeMilliseconds());

    private static StoredHost ToStored(HostConfigEntity r) => new(
        r.Name,
        r.Endpoint,
        new HostSafetyOverrides(
            r.SafetyReadOnly is { } ro ? ro != 0 : null,
            FromJson(r.SafetyManagedScope),
            FromJson(r.SafetyVisibleScope),
            FromJson(r.SafetyProtectedNames),
            r.SafetySelfContainer),
        DateTimeOffset.FromUnixTimeMilliseconds(r.CreatedAt));

    private static string? ToJson(IReadOnlyList<string>? list) => list is null ? null : JsonSerializer.Serialize(list);

    private static string[]? FromJson(string? json) => json is null ? null : JsonSerializer.Deserialize<string[]>(json) ?? [];
}
