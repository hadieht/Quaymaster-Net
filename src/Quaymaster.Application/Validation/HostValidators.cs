using FluentValidation;
using Quaymaster.Application.Abstractions;

namespace Quaymaster.Application.Validation;

/// <summary><c>POST /system/hosts</c> body (strict).</summary>
public sealed record RegisterHostRequest(string? Name, string? Endpoint, HostSafetyOverridesRequest? SafetyOverrides)
{
    /// <summary>Maps a validated request onto the registration (call only after validation succeeded).</summary>
    public HostRegistration ToRegistration() => new(
        Name ?? throw new InvalidOperationException("validated: name"),
        Endpoint ?? throw new InvalidOperationException("validated: endpoint"),
        SafetyOverrides is { } s
            ? new HostSafetyOverrides(s.ReadOnly, s.ManagedScope, s.VisibleScope, s.ProtectedNames, s.SelfContainer)
            : HostSafetyOverrides.None);
}

/// <summary>Optional per-host safety overrides; an omitted member inherits the global setting.</summary>
public sealed record HostSafetyOverridesRequest(
    bool? ReadOnly,
    string[]? ManagedScope,
    string[]? VisibleScope,
    string[]? ProtectedNames,
    string? SelfContainer);

public sealed class RegisterHostRequestValidator : AbstractValidator<RegisterHostRequest>
{
    private const int MaxListItems = 100;
    private const int MaxItemLength = 255;

    public RegisterHostRequestValidator()
    {
        RuleFor(x => x.Name).Cascade(CascadeMode.Stop)
            .NotNull().WithMessage("Required")
            .Must(HostRules.IsValidName).WithMessage($"Host name must be 1-{HostRules.MaxNameLength} characters: letters, digits, hyphen, underscore")
            .OverridePropertyName("name");
        RuleFor(x => x.Endpoint).Cascade(CascadeMode.Stop)
            .NotNull().WithMessage("Required")
            .Must(HostRules.IsValidEndpoint).WithMessage("Endpoint must start with unix://, tcp:// or docker:// (no whitespace)")
            .OverridePropertyName("endpoint");
        RuleFor(x => x.SafetyOverrides!.ManagedScope).Must(ValidList).WithMessage(ListMessage).OverridePropertyName("safetyOverrides.managedScope").When(x => x.SafetyOverrides is not null);
        RuleFor(x => x.SafetyOverrides!.VisibleScope).Must(ValidList).WithMessage(ListMessage).OverridePropertyName("safetyOverrides.visibleScope").When(x => x.SafetyOverrides is not null);
        RuleFor(x => x.SafetyOverrides!.ProtectedNames).Must(ValidList).WithMessage(ListMessage).OverridePropertyName("safetyOverrides.protectedNames").When(x => x.SafetyOverrides is not null);
        RuleFor(x => x.SafetyOverrides!.SelfContainer)
            .Must(s => s is null || (s.Length is > 0 and <= MaxItemLength && !s.Any(char.IsWhiteSpace)))
            .WithMessage($"String must contain 1-{MaxItemLength} non-whitespace character(s)")
            .OverridePropertyName("safetyOverrides.selfContainer")
            .When(x => x.SafetyOverrides is not null);
    }

    private static readonly string ListMessage = $"Expected at most {MaxListItems} non-empty strings of at most {MaxItemLength} character(s)";

    private static bool ValidList(string[]? list) =>
        list is null || (list.Length <= MaxListItems && list.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= MaxItemLength));
}
