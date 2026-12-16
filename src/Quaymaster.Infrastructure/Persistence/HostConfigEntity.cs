namespace Quaymaster.Infrastructure.Persistence;

#pragma warning disable CA1812 // instantiated by EF (SqlQuery projection)

/// <summary>
/// A row of <c>host_configs</c> (created by the <c>HostConfigs</c> migration): one registered Docker host. Safety
/// columns are <c>NULL</c> when the host inherits the global setting; list columns hold a JSON string array. Accessed
/// with parameterised SQL like the other Baseline-owned tables, so it is not part of the EF model snapshot.
/// </summary>
internal sealed class HostConfigEntity
{
    public long Id { get; set; }

    public string Name { get; set; } = "";

    public string Endpoint { get; set; } = "";

    public long? SafetyReadOnly { get; set; }

    public string? SafetyManagedScope { get; set; }

    public string? SafetyVisibleScope { get; set; }

    public string? SafetyProtectedNames { get; set; }

    public string? SafetySelfContainer { get; set; }

    public long CreatedAt { get; set; }
}

#pragma warning restore CA1812
